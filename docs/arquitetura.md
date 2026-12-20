# Arquitetura do LyricMind

Este documento descreve a arquitetura real implementada hoje no repositório (solução principal em **.NET 10 + Avalonia UI**) e como ela evoluiu a partir do protótipo da Fase 0 em Python.

---

## 1. Visão Geral do Pipeline

O LyricMind evita o uso contínuo de visão computacional ou LLMs pesados. Em vez disso, usa um pipeline local orientado a eventos, com latência previsível e custo operacional zero quando executado com **Whisper.net** offline:

```text
[Áudio: Mic / USB / NDI Audio]
        │  SoundFlowAudioCapture (16 kHz mono F32 + buffer circular + VU)
        ▼
[Transcrição: NativeWhisperSession]
        │  Whisper.net 1.9.1 (ggml-large-v3-turbo-q5_0.bin · Metal/CPU)
        │  Ganho suave (AGC) + extração de delta (TranscriptDeltaExtractor)
        ├──► Fluxo Louvor ──► SlideTracker ──► LiveProjectionRunner ──► HolyricsClient (HTTP LAN)
        └──► Fluxo Palavra ─► BibleReferenceParser (memória livro/cap) ─► HolyricsClient.ShowVerseAsync
```

---

## 2. Camadas e Projetos (.NET 10)

A solução [`AgenteMultimidia.sln`](../AgenteMultimidia.sln) segue separação limpa em três camadas (com `Nullable=enable` e `TreatWarningsAsErrors=true` em [`Directory.Build.props`](../Directory.Build.props)):

### `AgenteMultimidia.Core` (sem dependências de UI ou SO)
- **Contratos plugáveis (`Abstractions/Contracts.cs`):**
  - `IAudioSource`: captura de áudio PCM 16 kHz mono (`FullMix` ou `VocalAux`).
  - `ISttProvider`: motor de transcrição (offline ou nuvem).
  - `IProjectionController`: controle de software de projeção (`ShadowMode`, slides, `F9`, versículos, leitura e cadastro).
  - `ISettingsStore`: persistência de configurações locais.
- **Alinhamento de Louvor (`Alignment/`):**
  - `TextNormalizer`: normalização PT-BR (remoção de acentos, pontuação e tokenização).
  - `SlideTracker`: janela deslizante sobre transcrição em tempo real, suportando **Modo Exato** (padrão — avança ao completar a frase final ou iniciar o próximo slide) e **Modo Antecipação** (opcional), pulo para refrão/ponte, *cooldown* anti-tremor e `HOLD` em falas espontâneas.
- **Orquestração (`Orchestration/LiveProjectionRunner.cs`):**
  - Coordena `SlideTracker` + `IProjectionController`, aplica **Kill-Switch (`Pause`/`Resume`)**, sincronização manual e ocultação automática de texto (`SetTextHiddenAsync` / `F9`) após pausas instrumentais prolongadas, reexibindo automaticamente quando a voz retorna.
- **Palavra (`Bible/BibleReferenceParser.cs`):**
  - Expressões regulares PT-BR para livros da Bíblia (nomes completos e abreviações), memória contextual (`LastBook`, `LastChapter`) com expiração temporal para citações em duas partes (ex.: *"Isaías 55"* seguido de *"Versículo 3"*) e descarte de menções genéricas.
- **Descoberta e Formatação (`Discovery/` — P1):**
  - `SongIdentifier`: correspondência fuzzy de trecho cantado contra um catálogo de músicas.
  - `LyricsFormatter`: quebra letras brutas com marcações `[Verso]`/`[Refrão]` em slides balanceados.
  - *Nota:* ambos existem e estão cobertos por testes unitários, mas ainda aguardam integração ao fluxo automático da UI desktop.

### `AgenteMultimidia.Infrastructure`
- **`Audio/SoundFlowAudioCapture.cs`:** captura nativa via `SoundFlow 1.4.2` (`MiniAudioEngine` — CoreAudio no macOS, WASAPI no Windows), com listagem de dispositivos reais, fallback seguro para o dispositivo padrão do SO e cálculo de RMS global + RMS recente (1,5 s).
- **`Stt/NativeWhisperSession.cs`:** motor nativo `Whisper.net 1.9.1` (com runtime Metal para Apple Silicon e CPU), download automático do modelo GGML (~547 MB) na 1ª execução, AGC suave para microfones de baixo ganho e suporte tanto a microfone ao vivo quanto a replay de arquivo WAV.
- **`Stt/TranscriptDeltaExtractor.cs`:** extrai apenas as palavras novas entre janelas deslizantes sobrepostas e filtra alucinações comuns do Whisper.
- **`Stt/HardwareAdvisor.cs`:** inspeciona arquitetura/núcleos do sistema para recomendar o motor adequado.
- **`Projection/HolyricsClient.cs`:** cliente HTTP local para o Holyrics API Server (`GetCurrentPresentation`, `GetSong`, `ActionNext`, `ActionPrevious`, `ActionGoToIndex`, `SetF9`, `ShowVerse`, `CreateItem/CreateSong`), bloqueando automaticamente chamadas de escrita quando `ShadowMode = true`.
- **`Persistence/JsonSettingsStore.cs`:** grava e carrega configurações em JSON na pasta de dados do usuário (`ApplicationData`).
- *Legado em revisão:* `Stt/WhisperBridgeProcess.cs` (ponte antiga para script Python, não utilizada pelo fluxo desktop atual).

### `AgenteMultimidia.Desktop`
- **Avalonia UI `12.2.2`** multiplataforma (macOS e Windows), tema **Escuro / Claro / Sistema**, atalhos de cabine (`Espaço`, `←`, `→`, `R`, `F9`, `S`), polling automático do Holyrics a cada 3 s após conexão confirmada e modo CLI `--diag` em `Program.cs` para diagnóstico rápido de áudio e Whisper.net.

---

## 3. Topologia de Rede Recomendada na Igreja

O LyricMind foi desenhado para rodar **sem instalar nada extra no PC do Holyrics**:

1. **PC da Cabine (Windows):** executa o **Holyrics** com o **API Server** ativado na rede local (ex.: `http://192.168.1.50:8080`).
2. **PC da Live (vMix) ou Mesa de Som:** envia o áudio para o computador do LyricMind via **NDI** (`NDI Virtual Input` no Mac/PC → dispositivo virtual `NDI Audio`) ou interface USB/auxiliar.
3. **Computador do LyricMind (Mac Apple Silicon ou Windows):** processa o áudio localmente com `Whisper.net` e envia apenas comandos HTTP JSON leves para o Holyrics na mesma LAN.

---

## 4. Legado da Fase 0 (Python)

As pastas [`src/agente_multimidia/`](../src/agente_multimidia/), [`scripts/`](../scripts/) e os arquivos `tests/test_*.py` correspondem à **Fase 0** (protótipo inicial e benchmarks de STT que compararam Deepgram Nova-2/Nova-3, Deepgram Whisper-Large e Whisper local em gravações reais de culto).

Esses arquivos foram preservados temporariamente para referência e reprodutibilidade dos experimentos da Fase 0.

---

## 5. Próximas Etapas Arquiteturais

1. **Validação em campo com Holyrics API Server real:** confirmar payloads exatos (`ActionGoToIndex`, `SetF9`, `ShowVerse`, `GetCurrentPresentation`) na versão instalada na cabine.
2. **Integração P1 na UI:** conectar `GetSongs` + `SongIdentifier` + confirmação de 1 clique (e cadastro opcional via `CreateSong` para quem tiver *Holyrics Plan* + permissão avançada de script).
3. **Provedores plugáveis adicionais:** implementações C# de `ISttProvider` para Groq/Deepgram (para máquinas sem GPU/Apple Silicon) e adaptadores futuros de `IProjectionController` (Spresenter MIDI, ProPresenter, OpenLP).
