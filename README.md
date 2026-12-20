<p align="center">
  <img src="src/AgenteMultimidia.Desktop/Assets/app-icon.png" alt="LyricMind Logo" width="88" />
</p>

<h1 align="center">LyricMind</h1>

<p align="center">
  <strong>Assistente desktop local e multiplataforma (.NET 10 + Avalonia UI) para automação de projeção em cultos ao vivo com foco no Holyrics.</strong>
</p>

<p align="center">
  <em>Status: em desenvolvimento ativo (pré-lançamento) · 100% offline via Whisper.net · Licença ainda não definida</em>
</p>

---

## Visão Geral

O **LyricMind** escuta o áudio do culto em tempo real (microfone, interface de áudio ou áudio em rede via **NDI Virtual Input**), transcreve localmente com **Whisper.net** (sem custos por token e sem depender de internet durante o culto) e sincroniza/controla o **Holyrics** via **API Server HTTP local**.

Ele nasceu para substituir automações baseadas em visão computacional/LLMs contínuos (caras e lentas) por um pipeline leve, orientado a eventos e seguro para operação de cabine:

- **Louvor (Passagem automática de slides):** acompanha o canto em mix completo (*banda + voz*), suporta **Modo Exato** (padrão) ou **Antecipação**, retorno ao refrão, *cooldown* anti-tremor, `HOLD` em momentos espontâneos e **ocultação automática de texto (`F9`)** em pausas instrumentais.
- **Palavra (Referências bíblicas):** identifica citações bíblicas faladas em português (incluindo memória contextual em duas etapas, ex.: *"Isaías 55"* → *"Versículo 3"*), ignora menções genéricas (*"a Bíblia fala"*) e projeta via `ShowVerse` na versão configurada (`ARA`, `NVI`, `ACF`, `NTLH`, `NVT`).
- **Operação segura de cabine:** inicia por padrão em **`SHADOW MODE`** (simula na tela sem enviar comandos ao telão) e conta com **Kill-Switch instantâneo (`Espaço`)**.
- **Arquitetura plugável:** desenhada com interfaces desacopladas (`IAudioSource`, `ISttProvider`, `IProjectionController`) pensando em futura abertura open source e suporte a outros softwares de projeção (ex.: Spresenter, ProPresenter, OpenLP).

---

## Estado Real do Projeto

> Transparência sobre o que já funciona hoje versus o que ainda está em construção.

| Área | Status Atual | Detalhes |
| :--- | :---: | :--- |
| **App Desktop (.NET 10 + Avalonia UI 12.2.2)** | ✅ Implementado | Interface com 3 abas (**Louvor**, **Palavra**, **Setup**), tema Escuro/Claro/Sistema e atalhos de teclado. |
| **Transcrição local offline (`Whisper.net 1.9.1`)** | ✅ Implementado | Download automático sob demanda do modelo `ggml-large-v3-turbo-q5_0.bin` (~547 MB), aceleração Metal (Apple Silicon) e CPU. |
| **Captura nativa de áudio (`SoundFlow 1.4.2`)** | ✅ Implementado | CoreAudio (macOS) e WASAPI (Windows), seleção de dispositivo real (incl. `NDI Audio`), ganho suave (AGC) e barra VU. |
| **Alinhamento de slides (`SlideTracker` + `LiveProjectionRunner`)** | ✅ Testado (unitário + replay) | Modo Exato / Antecipação, pulo para refrão, *cooldown*, Kill-Switch e `F9` automático em pausas instrumentais. |
| **Parser de referências bíblicas (`BibleReferenceParser`)** | ✅ Testado (unitário + mic) | Extração PT-BR com memória de livro/capítulo (TTL) e filtro de menções genéricas. |
| **Integração HTTP com Holyrics (`HolyricsClient`)** | 🟡 Parcial (testado com mocks) | `TestConnection`, `GetCurrentPresentation` (sync automático a cada 3s + botão `↻ Holyrics`), `GetSong`, `ActionNext/Previous/GoToIndex`, `SetF9`, `ShowVerse`, `CreateSongAsync`. **Ainda requer validação em um Holyrics API Server real.** |
| **Busca no catálogo + cadastro automático de música nova (P1)** | 🟡 Núcleo pronto / UI pendente | `SongIdentifier`, `LyricsFormatter` e `CreateSongAsync` existem no código e em testes unitários, mas **ainda não estão integrados ao fluxo automático da interface desktop**. |
| **Provedores STT em nuvem (`Groq`, `Deepgram`) no app Desktop** | ⏳ Planejado | Opções listadas no dropdown de Setup; hoje o motor ativo no Desktop é o `Whisper.net Local`. *(Deepgram foi testado apenas nos scripts Python da Fase 0.)* |
| **Outros softwares de projeção (Spresenter, ProPresenter, OpenLP)** | ⏳ Planejado | Contrato `IProjectionController` definido; apenas `HolyricsClient` está implementado. |

---

## Requisitos

### Obrigatórios (Aplicação Principal — .NET)
- **.NET SDK 10.0** (o arquivo [`global.json`](global.json) especifica `10.0.202` com `rollForward: latestFeature`).
- **Sistema operacional:** macOS (Apple Silicon com Metal ou x64) ou Windows 10/11.
- **Conexão à internet na 1ª execução:** apenas para restaurar pacotes NuGet e baixar automaticamente o modelo `ggml-large-v3-turbo-q5_0.bin` (~547 MB) para a pasta `models/`. Depois disso, o motor local roda **100% offline**.

### Opcionais (Conforme o Cenário)
- **Holyrics** com **API Server** ativado na mesma rede local (`Arquivo → Configurações → API Server`) — veja o guia passo a passo em [docs/guia_conexao_holyrics.md](docs/guia_conexao_holyrics.md).
- **NDI Tools** (`NDI Virtual Input`) caso deseje receber o áudio pela rede a partir do **vMix** (ou outro software NDI) sem cabos adicionais.
- **Python 3.9+** apenas se quiser executar o protótipo histórico da Fase 0 (`src/agente_multimidia/`) ou os scripts de benchmark em `scripts/`.

---

## Instalação e Execução

### 1. Restaurar, compilar e rodar os testes (.NET)

```bash
dotnet restore AgenteMultimidia.sln
dotnet build AgenteMultimidia.sln
dotnet test AgenteMultimidia.sln
```

### 2. Executar o LyricMind Desktop

```bash
dotnet run --project src/AgenteMultimidia.Desktop/AgenteMultimidia.Desktop.csproj
```

### 3. Diagnóstico rápido de áudio e Whisper.net (CLI)

Verifica dispositivos de entrada detectados pelo `SoundFlow`, nível RMS do microfone e carregamento do modelo `Whisper.net`:

```bash
dotnet run --project src/AgenteMultimidia.Desktop/AgenteMultimidia.Desktop.csproj -- --diag
```

### 4. Empacotar como aplicativo `.app` no macOS

Após compilar (`dotnet build`), você pode gerar o bundle `dist/LyricMind.app` com ícone no Dock e assinatura ad-hoc para permissão de microfone:

```bash
bash scripts/build_mac_app.sh
open dist/LyricMind.app
```

> **Permissão de Microfone no macOS:** caso o medidor VU fique zerado, autorize o **LyricMind** (ou o Terminal ao rodar via `dotnet run`) em *Ajustes do Sistema → Privacidade e Segurança → Microfone*.

### 5. Testes do protótipo legado da Fase 0 (Python — opcional)

No macOS/Linux:

```bash
PYTHONPATH=src python3 -m unittest discover -s tests -v
PYTHONPATH=src python3 -m agente_multimidia.cli simulate --lyrics data/examples/exemplo_louvor.txt
```

No Windows (PowerShell):

```powershell
$env:PYTHONPATH="src"
python -m unittest discover -s tests -v
python -m agente_multimidia.cli simulate --lyrics data/examples/exemplo_louvor.txt
```

---

## Como Usar

1. **Conecte ao Holyrics (opcional para testes locais):**
   - No PC do Holyrics, ative o **API Server**, gere um **Token** e anote o **IPv4** e a **Porta**.
   - No LyricMind, abra a aba **Setup → 3. Projeção (Holyrics)**, preencha `http://<IP>:<PORTA>` e o Token, clique em **Testar Conexão** e depois em **Salvar**.
   - Consulte o guia passo a passo: [docs/guia_conexao_holyrics.md](docs/guia_conexao_holyrics.md).
2. **Escolha a entrada de áudio:**
   - Em **Setup → 1. Entrada de Áudio**, clique em **`↻ Atualizar`** e selecione o microfone, interface USB ou **`NDI Audio`** (via NDI Virtual Input).
3. **Opere com segurança na aba Louvor ou Palavra:**
   - Comece em **`SHADOW MODE`** (amarelo — nada é enviado ao telão).
   - Clique em **`● Microfone`** para iniciar a escuta em tempo real.
   - Se conectado ao Holyrics, a música aberta lá sincroniza automaticamente a cada 3s (ou clique em **`↻ Holyrics`**). Sem Holyrics, use os exemplos locais ou clique em **`✎ Editar`** para colar qualquer letra.
   - Quando estiver confiante, clique em **`SHADOW MODE`** para alternar para **`AO VIVO`** (verde).

### Atalhos de Teclado (Cabine)

| Tecla | Ação |
| :---: | :--- |
| `Espaço` | **Kill-Switch** — pausa ou retoma a automação da IA imediatamente |
| `→` / `←` | Avança ou volta slide manualmente |
| `R` | Pula direto para o primeiro slide de Refrão/Ponte |
| `F9` | Oculta ou mostra o texto no Holyrics (tela limpa mantendo o slide) |
| `S` | Alterna entre `SHADOW MODE` e `AO VIVO` |

*(Os atalhos são ignorados automaticamente enquanto você digita em qualquer campo de texto.)*

---

## Arquitetura

```text
Entrada de Áudio (Mic / USB / NDI Audio)
        │  SoundFlowAudioCapture (IAudioSource · 16 kHz mono)
        ▼
Transcrição Local (NativeWhisperSession · Whisper.net GGML + AGC)
        │  Delta de texto + silêncio + VU
        ├──► Aba Louvor: SlideTracker (Modo Exato / Antecipação / Refrão / HOLD)
        │         └──► LiveProjectionRunner (Kill-Switch + F9 automático)
        │                   └──► HolyricsClient (IProjectionController · HTTP LAN)
        │
        └──► Aba Palavra: BibleReferenceParser (Regex PT-BR + Memória Livro/Cap)
                            └──► HolyricsClient.ShowVerseAsync (HTTP LAN)
```

### Estrutura do Repositório

```text
AgenteMultimidia/
├── AgenteMultimidia.sln                  # Solução principal .NET 10
├── Directory.Build.props                 # net10.0, Nullable, TreatWarningsAsErrors
├── global.json                           # SDK .NET 10.0.202
├── src/
│   ├── AgenteMultimidia.Core/            # Domínio, contratos plugáveis, SlideTracker,
│   │                                     # BibleReferenceParser, SongIdentifier, LyricsFormatter,
│   │                                     # LiveProjectionRunner (sem dependências de UI/SO)
│   ├── AgenteMultimidia.Infrastructure/  # SoundFlowAudioCapture, NativeWhisperSession,
│   │                                     # HolyricsClient, JsonSettingsStore, HardwareAdvisor
│   ├── AgenteMultimidia.Desktop/         # App Avalonia UI 12.2.2 (Views, ViewModels, Assets)
│   └── agente_multimidia/                # Protótipo legado Python (Fase 0 / CLI offline)
├── tests/
│   ├── AgenteMultimidia.Core.Tests/      # Testes unitários C# (xUnit — 19 testes)
│   └── test_*.py                         # Testes unitários Python da Fase 0 (unittest — 9 testes)
├── scripts/                              # Empacotamento macOS (build_mac_app.sh) e benchmarks STT
├── docs/
│   ├── arquitetura.md                 # Arquitetura detalhada e decisões técnicas
│   ├── guia_conexao_holyrics.md       # Guia passo a passo (Holyrics + LyricMind)
│   └── tutorial_yt_dlp.md             # Notas de uso do yt-dlp para coleta de áudio de teste
├── CONTRIBUTING.md                       # Guia para futuros contribuidores
└── SECURITY.md                           # Práticas de segurança e tratamento de segredos
```

Mais detalhes técnicos em [docs/arquitetura.md](docs/arquitetura.md).

---

## Segurança no Culto

- **`SHADOW MODE` por padrão:** enquanto estiver ativo, nenhuma requisição HTTP de escrita (`ActionNext`, `ActionGoToIndex`, `SetF9`, `ShowVerse`, `CreateSong`) é enviada ao Holyrics — apenas leituras para sincronização.
- **Kill-Switch (`Espaço`):** suspende a automação instantaneamente e limpa a janela do alinhador ao retomar.
- **Privacidade local:** com o `Whisper.net Local`, nenhum áudio do culto sai da sua rede.
- Consulte [SECURITY.md](SECURITY.md) para detalhes sobre tokens e boas práticas.

---

## Contribuição

Este projeto está sendo estruturado para abertura open source futura. Veja as diretrizes de ambiente, padrões de código, testes e extensões plugáveis em [CONTRIBUTING.md](CONTRIBUTING.md).

---

## Licença

**Licença ainda não definida.** Até que uma licença open source seja oficialmente escolhida e adicionada ao repositório (`LICENSE`), todos os direitos permanecem reservados ao autor.
