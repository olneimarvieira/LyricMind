#!/usr/bin/env python3
"""Resume os tempos por janela (WindowTrace) de um log de eventos do LyricMind.

Uso: analisar_latencia.py evento.jsonl [--sessao ID] [--inicios inicios.csv] [--deslocamento S]

inicios.csv: uma linha "slide,segundos" por início audível, na ordem cantada (slide como aparece na tela, a partir de 1).
--deslocamento: segundo da sessão em que a música começou, se os inícios foram anotados a partir do zero da gravação.
"""
import argparse
import csv
import json


def resumo(nome, valores):
    if not valores:
        print(f"{nome:<38} sem dados")
        return
    v = sorted(valores)
    p = lambda q: v[min(len(v) - 1, int(q * len(v)))]
    print(f"{nome:<38} n={len(v):<5} mediana={p(.5):8.0f}  p90={p(.9):8.0f}  max={v[-1]:8.0f} ms")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("log")
    ap.add_argument("--sessao")
    ap.add_argument("--inicios")
    ap.add_argument("--deslocamento", type=float, default=0.0)
    ap.add_argument("--tolerancia", type=float, default=10.0, help="atraso máximo, em s, para associar troca e início")
    a = ap.parse_args()

    linhas = []
    with open(a.log, encoding="utf-8-sig") as f:
        for linha in f:
            try:
                e = json.loads(linha)
            except ValueError:
                continue
            if e.get("kind") == "WindowTrace" and e.get("timing"):
                linhas.append(e)
    if not linhas:
        raise SystemExit("Nenhum WindowTrace no log. Ligue a auditoria no Setup antes do teste.")

    # O relógio recomeça a cada sessão: misturar sessões invalidaria a comparação.
    sessao = a.sessao or linhas[-1]["sessionId"]
    linhas = [e for e in linhas if e["sessionId"] == sessao]
    if not linhas:
        raise SystemExit(f"Sessão {sessao} não encontrada.")

    t = [e["timing"] for e in linhas]
    print(f"Sessão {sessao}: {len(linhas)} janelas")
    entradas = [x["input"] for x in t]
    print("Entradas:", ", ".join(f"{k}={entradas.count(k)}" for k in sorted(set(entradas))))
    print("Seguradas pelo cooldown:", sum(x["blockedByCooldown"] for x in t), "· envios com falha:", sum(x["sendFailed"] for x in t))
    dif = lambda b, c: [x[b] - (x[c] if c else 0) for x in t if x.get(b) is not None and (not c or x.get(c) is not None)]
    resumo("Fim da janela -> reconhecimento", dif("asrReturnedMs", None))
    resumo("Reconhecimento -> decisão", dif("decidedMs", "asrReturnedMs"))
    resumo("Decisão -> envio", dif("sendStartedMs", "decidedMs"))
    resumo("Envio -> resposta do Holyrics", dif("sendFinishedMs", "sendStartedMs"))
    fins = [e["sessionSeconds"] for e in linhas]
    resumo("Intervalo entre janelas", [(y - x) * 1000 for x, y in zip(fins, fins[1:])])

    trocas = []
    for e in linhas:
        x = e["timing"]
        if e.get("actionLabel") in (None, "Hold") or x["sendFailed"]:
            continue
        fim = x.get("sendFinishedMs")
        trocas.append((e["sessionSeconds"] + (fim if fim is not None else x["decidedMs"]) / 1000, e["toSlideIndex"] + 1, e.get("detail", "")))
    if not a.inicios:
        print("\nTrocas:")
        for quando, slide, motivo in trocas:
            print(f"  {quando:7.1f} s  slide {slide:<3} {motivo}")
        return

    with open(a.inicios, encoding="utf-8-sig") as f:
        inicios = [(int(r[0]), float(r[1]) + a.deslocamento) for r in csv.reader(f) if len(r) >= 2 and r[0].strip().isdigit()]
    livres, atrasos, perdidas = list(trocas), [], 0
    print("\nslide  início   troca    atraso")
    for slide, inicio in inicios:
        # Até 3 s antes do início conta como antecipação da mesma troca.
        achada = next((x for x in livres if x[1] == slide and -3 <= x[0] - inicio <= a.tolerancia), None)
        if achada is None:
            perdidas += 1
            print(f"{slide:>5} {inicio:7.1f}        -         -")
            continue
        livres.remove(achada)
        atrasos.append((achada[0] - inicio) * 1000)
        print(f"{slide:>5} {inicio:7.1f} {achada[0]:7.1f}  {achada[0] - inicio:+6.1f} s")
    print()
    resumo("Atraso percebido", atrasos)
    print(f"Perdidas: {perdidas} · sem início correspondente (possíveis falsas): {len(livres)}")
    for quando, slide, motivo in livres:
        print(f"  {quando:7.1f} s  slide {slide:<3} {motivo}")


if __name__ == "__main__":
    main()
