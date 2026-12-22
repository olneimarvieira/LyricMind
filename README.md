<p align="center">
  <img src="src/AgenteMultimidia.Desktop/Assets/app-icon.png" alt="LyricMind Logo" width="88" />
</p>

<h1 align="center">LyricMind</h1>

<p align="center">
  <strong>Assistente desktop local e multiplataforma (.NET 10 + Avalonia UI) para automação e operação assistida de projeção em cultos ao vivo com foco no Holyrics.</strong>
</p>

<p align="center">
  <em>Status: em desenvolvimento ativo (pré-lançamento) · 100% offline via Whisper.net · Licença ainda não definida</em>
</p>

---

## Visão Geral

O **LyricMind** escuta o áudio do culto em tempo real (microfone, interface USB ou áudio em rede via **NDI Virtual Input**), transcreve localmente com **Whisper.net** (custo zero por token e sem depender de internet durante o culto) e sincroniza/controla o **Holyrics** via **API Server HTTP local**.

### Principais recursos implementados

- **Operação limpa separada de testes:** as abas **Louvor** e **Palavra** são dedicadas exclusivamente à operação ao vivo ou em `SHADOW MODE`, enquanto ensaios, música demo, `Replay WAV` e parser ficam isolados em **Setup → Testes & Simulação** com monitor próprio em tempo real.
- **Controle global no topo:** botão único **`● Ativar Áudio`** (válido para todo o app), switch compacto **Claro/Escuro** (padrão seguindo o sistema operacional), status do **Holyrics**, **`SHADOW MODE`** e **Kill-Switch (`Espaço`)**.
- **Louvor inteligente (similaridade fuzzy + anti-oscilação):**
  - Sincronização automática contínua da música ativa no Holyrics (`GetCurrentPresentation`, a cada 2,5 s) + busca manual estilo Holyrics (`SearchLyrics` + `GetSong` + `ShowLyrics`) e **Repertório da Sessão**.
  - Alinhamento tolerante a palavras trocadas/ausentes pelo STT, **Modo Exato** (padrão), proteção contra oscilação (`4 → 5 → 4`) e saltos espúrios (`3 → 13`), `HOLD` em falas espontâneas, rollback em falha HTTP e **F9 automático** em pausas instrumentais prolongadas.
- **Palavra completa (voz + busca manual estilo Holyrics):**
  - Parser PT-BR com números por extenso, memória em 3 etapas (`livro → capítulo → versículo`), comandos contextuais de voz (*"próximo versículo"*, *"volta um"*) com proteção contra frases narrativas/negadas e guarda de limite de capítulo.
  - Busca manual rápida (`João 3:16`, `Sl 23`) e estruturada (**Livro + Capítulo + Versículo**) + lista limpa de **Versículos Utilizados**.
  - Reconhecimento de versões faladas (*"na NVI"*, *"Nova Versão Internacional"*, etc.) + detector por leitura (`BibleVersionDetector`) quando houver catálogos locais verificados.
  - Texto auxiliar opcional da **Bíblia Livre (`porbr2018`, CC BY 3.0 BR)** explicitamente separado do preview fiel da versão projetada ([atribuição](data/bibles/consultation/ATTRIBUTION.md)).
- **Roteamento automático Louvor ↔ Palavra:** alterna entre modos automaticamente pela fala/canto (com proteção contra eventos remotos obsoletos e reabertura da música no Holyrics via `ShowLyrics` usando o ID real retido).
- **Auditoria local por evento & Relatório Pós-Culto:** registro NDJSON opt-in (desativado por padrão), agrupado por culto/evento, sem áudio e sem segredos, com linha do tempo correlacionada e avaliação humana de assertividade (**Setup → Relatório Pós-Culto**).

---

## Estado Real do Projeto

| Área | Status | Detalhes |
| :--- | :---: | :--- |
| **App Desktop (.NET 10 + Avalonia UI 12.2.2)** | ✅ Implementado | 3 abas principais (**Louvor**, **Palavra**, **Setup** com menu lateral em 3 seções), switch Claro/Escuro (padrão Sistema) e atalhos de cabine. |
| **Transcrição local offline (`Whisper.net 1.9.1`)** | ✅ Implementado | Modelo `ggml-large-v3-turbo-q5_0.bin` (~547 MB) baixado sob demanda, aceleração Metal (Apple Silicon) e CPU, extração de delta e filtro de alucinações. |
| **Captura nativa de áudio (`SoundFlow 1.4.2`)** | ✅ Implementado | CoreAudio (macOS) e WASAPI (Windows), seleção de dispositivos reais (`NDI Audio`, USB, Mic), AGC suave e VU. |
| **Alinhamento de Louvor + F9 (`SlideTracker` + `LiveProjectionRunner`)** | ✅ Testado (unitário + replay) | Tolerância fuzzy de 1 palavra, anti-oscilação, confirmação dupla para saltos distantes, rollback em falha HTTP e F9 instrumental. |
| **Roteamento Louvor ↔ Palavra (`ServiceModeRouter`)** | ✅ Testado (unitário) | Troca automática com epoch anti-corrida, `ShowLyrics` para reabertura da música retida e respeito a `SHADOW`/Pausa. |
| **Palavra (Parser + Comandos de Voz + Busca Manual + Versão)** | ✅ Testado (unitário) | 66 livros, busca estilo Holyrics, navegação por voz com guardas, consulta separada Bíblia Livre (CC BY 3.0 BR) e detector de versão. |
| **Auditoria Local & Relatório Pós-Culto (`JsonlEventAuditStore`)** | ✅ Testado (unitário) | NDJSON local opt-in por culto/evento, retenção configurável (padrão 30 dias), sanitização de segredos e assertividade por julgamento humano. |
| **Integração HTTP Holyrics (`HolyricsClient`)** | 🟡 Parcial (testado com mocks + leitura real) | `GetCurrentPresentation`, `GetSong`, `SearchLyrics`, `ShowLyrics`, `ActionNext/Previous/GoToIndex`, `SetF9`, `ShowVerse`. *`ShowLyrics` e apresentações com lacunas em `slide_number` ainda requerem validação em uso ao vivo na cabine.* |
| **Identificação automática de música não aberta pelo canto** | ⏳ Próxima etapa | Busca manual via `SearchLyrics` já está integrada em Louvor; descoberta totalmente autônoma pelo canto (e estudo de cadência/canal do regente) em fase de planejamento. |
| **Provedores STT em nuvem (`Groq`, `Deepgram`) e outros projetores** | ⏳ Planejado | Contratos plugáveis prontos (`ISttProvider`, `IProjectionController`); implementação ativa hoje é `Whisper.net Local` + `HolyricsClient`. |

---

## Requisitos

- **.NET SDK 10.0** ([`global.json`](global.json) especifica `10.0.202` com `rollForward: latestFeature`).
- **SO:** macOS (Apple Silicon com Metal ou x64) ou Windows 10/11.
- **Internet apenas na 1ª execução** (pacotes NuGet + download do modelo Whisper ~547 MB para `models/`). Depois roda **100% offline**.
- **Opcionais:** Holyrics com **API Server** ativo na LAN ([guia](docs/guia_conexao_holyrics.md)) e **NDI Tools (`NDI Virtual Input`)** para receber áudio de rede do vMix.

---

## Instalação e Execução

```bash
# 1. Restaurar, compilar e rodar a suíte unitária completa
dotnet restore AgenteMultimidia.sln
dotnet build AgenteMultimidia.sln
dotnet test AgenteMultimidia.sln

# 2. Executar o LyricMind Desktop
dotnet run --project src/AgenteMultimidia.Desktop/AgenteMultimidia.Desktop.csproj

# 3. Diagnóstico rápido de áudio e Whisper.net (CLI)
dotnet run --project src/AgenteMultimidia.Desktop/AgenteMultimidia.Desktop.csproj -- --diag

# 4. Empacotar e assinar como .app no macOS
bash scripts/build_mac_app.sh
open dist/LyricMind.app
```

> **Permissões no macOS:** autorize **Microfone** e **Rede Local** para o **LyricMind** em *Ajustes do Sistema → Privacidade e Segurança*.

---

## Como Usar

1. **Configure em `Setup → Conexões & Áudio`:**
   - Escolha a entrada de áudio (`NDI Audio`, USB ou Microfone).
   - Preencha URL (`http://<IP>:<PORTA>`) e Token do **Holyrics API Server**, clique em **Testar Conexão** e **Salvar** (veja [docs/guia_conexao_holyrics.md](docs/guia_conexao_holyrics.md)).
   - Com a conexão salva, o LyricMind sincroniza automaticamente a música ativa do Holyrics a cada 2,5 s.
2. **Teste com segurança em `Setup → Testes & Simulação`:**
   - Use **Replay WAV** (detecta automaticamente arquivos `.wav` em `data/audio/`) ou **Simular Texto** acompanhando STT, slides e detecção bíblica no próprio monitor da aba de testes.
3. **Opere em `Louvor` e `Palavra`:**
   - Comece em **`SHADOW MODE`** (amarelo — zero comandos de escrita ao Holyrics) e ative o áudio pelo botão **`● Ativar Áudio`** no topo.
   - Em **Louvor**, pesquise músicas direto na base do Holyrics ou acompanhe a música sincronizada automaticamente.
   - Em **Palavra**, use a voz ou a busca manual (rápida ou `Livro + Cap + Vers`).
   - Quando estiver seguro, alterne **`SHADOW MODE` → `AO VIVO`**.
4. **Avalie depois em `Setup → Relatório Pós-Culto`:**
   - Ative o registro local antes do culto para cruzar transcrições do Whisper com as trocas realizadas e julgar acertos, erros e omissões por evento.

### Atalhos de Teclado (Cabine)

| Tecla | Ação |
| :---: | :--- |
| `Espaço` | **Kill-Switch** — pausa ou retoma a automação da IA imediatamente |
| `→` / `←` | Avança ou volta **slide** (na aba Louvor) ou **versículo** (na aba Palavra) |
| `F9` | Oculta ou reexibe o texto no Holyrics (mantendo o slide/versículo) |
| `Cmd+Shift+S` / `Ctrl+Shift+S` | Alterna entre `SHADOW MODE` e `AO VIVO` (com trava contra toque acidental) |

*(Atalhos são ignorados automaticamente enquanto você digita em campos de texto, seletores ou campos numéricos.)*

---

## Arquitetura e Documentação

- **[docs/arquitetura.md](docs/arquitetura.md)** — arquitetura visual completa em diagramas Mermaid (pipeline, motor fuzzy de similaridade, anti-oscilação, F9, Palavra, auditoria e mapa da API Holyrics).
- **[docs/guia_conexao_holyrics.md](docs/guia_conexao_holyrics.md)** — passo a passo de configuração do Holyrics API Server e conexão com o LyricMind.
- **[data/bibles/consultation/ATTRIBUTION.md](data/bibles/consultation/ATTRIBUTION.md)** — licença (CC BY 3.0 BR) e limites de uso do texto auxiliar de consulta (Bíblia Livre).
- **[CONTRIBUTING.md](CONTRIBUTING.md)** e **[SECURITY.md](SECURITY.md)** — boas práticas de contribuição, privacidade e segurança.

---

## Segurança e Privacidade

- **`SHADOW MODE` por padrão**, trava `Cmd/Ctrl+Shift+S` e **Kill-Switch (`Espaço`)** imediato.
- **Proteção de rede local (LAN da Igreja):** conexões `http://` são permitidas apenas para endereços locais/privados da cabine (`localhost`, `192.168.x.x`, `10.x.x.x`, `172.16-31.x.x`, VPN/Tailscale `100.64.x.x` e `.local`), bloqueando envio acidental do token em texto aberto para IPs públicos da internet.
- **Processamento 100% local:** nenhum áudio é gravado em disco nem enviado para nuvem/terceiros; configurações e logs locais recebem permissões restritas (`0600`/`0700` em macOS/Linux) e escrita atômica.
- **Logs opt-in sanitizados:** tokens, credenciais de URL, `Bearer` e chaves são mascarados automaticamente antes de exibir erros ou gravar qualquer NDJSON local.

---

## Licença

**Licença ainda não definida.** Até que uma licença open source seja oficialmente escolhida e adicionada ao repositório (`LICENSE`), todos os direitos permanecem reservados ao autor.
