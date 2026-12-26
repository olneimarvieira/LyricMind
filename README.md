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

- **Operação limpa e unificada (`Culto | Setup`):** a aba **Culto** unifica **Louvor** e **Palavra** em um único palco estável (alternando suavemente entre os modos na lateral esquerda sem pular de tela), enquanto ensaios, música demo e player de áudios de teste ficam isolados em **Setup → Testes & Simulação** com monitor próprio em tempo real.
- **Controle global no topo:** botão único **`● Ativar Áudio`** (válido para todo o app), switch compacto **Claro/Escuro** (padrão seguindo o sistema operacional), status do **Holyrics**, **`SHADOW MODE`** e **Kill-Switch (`Espaço`)**.
- **Louvor inteligente (similaridade fuzzy + retorno em 2 palavras + recuperação F9 + aprendizado SQLite):**
  - Sincronização automática em 2 níveis da música ativa no Holyrics (`GetCurrentPresentation`, a cada 2,5 s) + busca manual estilo Holyrics (`SearchLyrics` + `GetSong` + `ShowLyrics`) e **Repertório da Sessão**.
  - **Busca automática pelo áudio:** em Louvor, quando o canto não combina com a música carregada, pesquisa trechos da transcrição no Holyrics, confere com a letra completa e abre a música encontrada no slide atual (em `SHADOW`, só carrega localmente). Em caso de dúvida entre músicas, mostra as opções para o operador.
  - Alinhamento tolerante a palavras trocadas/ausentes pelo STT, antecipação inteligente (padrão) e **Modo Exato**, via expressa de retorno em **2 palavras fortes únicas** (para Refrão/Ponte/Início/Final ou rotas aprendidas), proteção contra oscilação (`4 → 5 → 4`) e saltos espúrios (`3 → 13`), rollback em falha HTTP e **F9 automático** tanto em pausas instrumentais quanto em **descompasso (~3,8 s)** com **busca global** (posiciona no slide correto antes de reexibir o texto).
  - **Banco SQLite embarcado (`lyricmind.db`):** aprende gradualmente as transições reais da igreja (com teto de `+6%`, decaimento de 45 dias, autocorreção imediata quando o operador corrige em `< 4 s`, vínculo à assinatura estrutural dos slides, isolamento total de testes/demo e botão de reset no Setup).
- **Palavra completa (voz + busca manual estilo Holyrics):**
  - Parser PT-BR com números por extenso, memória em 3 etapas (`livro → capítulo → versículo`), comandos contextuais de voz (*"próximo versículo"*, *"volta um"*) com proteção contra frases narrativas/negadas e guarda de limite de capítulo.
  - Busca manual rápida (`João 3:16`, `Sl 23`) e estruturada (**Livro + Capítulo + Versículo**) + lista limpa de **Versículos Utilizados**.
  - Reconhecimento de versões faladas (*"na NVI"*, *"Nova Versão Internacional"*, etc.) + detector por leitura (`BibleVersionDetector`) quando houver catálogos locais verificados.
  - Texto auxiliar opcional da **Bíblia Livre (`porbr2018`, CC BY 3.0 BR)** explicitamente separado do preview fiel da versão projetada ([atribuição](data/bibles/consultation/ATTRIBUTION.md)).
- **Roteamento automático Louvor ↔ Palavra:** alterna entre modos automaticamente pela fala/canto (com proteção contra eventos remotos obsoletos e reabertura da música no Holyrics via `ShowLyrics` usando o ID real retido).
- **Auditoria local por evento & Relatório Pós-Culto:** registro NDJSON opt-in (desativado por padrão) em pasta configurável no Setup, agrupado por culto/evento, sem áudio e sem segredos, com linha do tempo correlacionada e avaliação humana de assertividade (**Setup → Relatório Pós-Culto**).

---

## Estado Real do Projeto

| Área | Status | Detalhes |
| :--- | :---: | :--- |
| **App Desktop (.NET 10 + Avalonia UI 12.2.2)** | ✅ Implementado | 2 abas principais (**Culto** com alternância fluida **Louvor ↔ Palavra** e **Setup** com menu lateral em 3 seções), switch Claro/Escuro (padrão Sistema) e atalhos de cabine. |
| **Transcrição local offline (`Whisper.net 1.9.1`)** | ✅ Implementado | Modelo `ggml-large-v3-turbo-q5_0.bin` (~547 MB) baixado sob demanda, aceleração Metal (Apple Silicon) e CPU, extração de delta e filtro de alucinações. |
| **Captura nativa de áudio (`SoundFlow 1.4.2`)** | ✅ Implementado | CoreAudio (macOS) e WASAPI (Windows), seleção de dispositivos reais (`NDI Audio`, USB, Mic), AGC suave e VU. |
| **Alinhamento de Louvor + F9 (`SlideTracker` + `LiveProjectionRunner`)** | ✅ Testado (unitário + replay) | Tolerância fuzzy de 1 palavra, retorno rápido em 2 palavras fortes, recuperação de descompasso com F9 (~3,8 s) + busca global, anti-oscilação e rollback em falha HTTP. |
| **Aprendizado Local de Transições (`SqliteSongTransitionStore`)** | ✅ Testado (unitário) | SQLite embarcado (`lyricmind.db`, WAL, `0600`) com teto `+6%`, decaimento de 45 dias, autocorreção `< 4 s`, assinatura SHA-256 dos slides e isolamento de testes. |
| **Roteamento Louvor ↔ Palavra (`ServiceModeRouter`)** | ✅ Testado (unitário) | Troca automática com epoch anti-corrida, `ShowLyrics` para reabertura da música retida e respeito a `SHADOW`/Pausa. |
| **Palavra (Parser + Comandos de Voz + Busca Manual + Versão)** | ✅ Testado (unitário) | 66 livros, busca estilo Holyrics, navegação por voz com guardas, consulta separada Bíblia Livre (CC BY 3.0 BR) e detector de versão. |
| **Auditoria Local & Relatório Pós-Culto (`JsonlEventAuditStore`)** | ✅ Testado (unitário) | NDJSON local opt-in por culto/evento, retenção configurável (padrão 30 dias), sanitização de segredos e assertividade por julgamento humano. |
| **Integração HTTP Holyrics (`HolyricsClient`)** | 🟡 Parcial (testado com mocks + leitura real) | `GetCurrentPresentation`, `GetSong`, `SearchLyrics`, `ShowLyrics`, `ActionNext/Previous/GoToIndex`, `GetF9`, `SetF9`, `ShowVerse`. *`ShowLyrics` e apresentações com lacunas em `slide_number` ainda requerem validação em uso ao vivo na cabine.* |
| **Identificação automática de música não aberta pelo canto** | 🟡 Implementado (falta validar com áudio e Holyrics reais) | `SongDiscoveryService` ligado à transcrição em Louvor: `SearchLyrics` + `GetSong` + conferência da letra + `ShowLyrics`. Não atua em Palavra. Estudo de cadência/canal do regente em planejamento. |
| **Provedores STT em nuvem (`Groq`, `Deepgram`) e outros projetores** | ⏳ Planejado | Contratos plugáveis prontos (`ISttProvider`, `IProjectionController`); implementação ativa hoje é `Whisper.net Local` + `HolyricsClient`. |

---

## Tecnologias e Componentes Embarcados (e por que existem)

O LyricMind é **100% nativo em .NET 10** (sem Python, sem Docker e sem servidores externos). Todos os motores abaixo já vêm embarcados no próprio aplicativo para garantir **latência mínima, operação 100% offline na cabine e zero custo recorrente**:

| Componente Embarcado | O que é / Onde fica | Por que precisamos dele |
| :--- | :--- | :--- |
| **`.NET 10` (C# nativo)** | Runtime e núcleo da aplicação (`Core`, `Infrastructure`, `Desktop`) | Entregar execução nativa rápida, tipagem forte, zero alocações no caminho crítico (`stackalloc`) e binário único multiplataforma (macOS e Windows) sem depender de Python ou scripts externos. |
| **`Avalonia UI 12.2.2`** | Interface gráfica desktop com bindings XAML compilados | Garantir uma UI responsiva, idêntica em macOS e Windows, com temas Claro/Escuro nativos e atalhos de cabine sem o consumo de RAM de um navegador Electron. |
| **`Whisper.net 1.9.1` (`whisper.cpp` + Metal/CPU)** | Motor de transcrição de fala em texto embarcado + modelo `ggml-large-v3-turbo-q5_0.bin` (~547 MB em `models/`) | Transcrever canto e pregação em português **100% offline**, com **custo US$ 0 por culto**, privacidade total (nenhum áudio sai da igreja) e aceleração por GPU Metal no Apple Silicon. |
| **`SoundFlow 1.4.2` (CoreAudio / WASAPI)** | Captura nativa de áudio 16 kHz mono em baixa latência | Ler diretamente qualquer interface real do computador (mesa USB, microfone ou **NDI Virtual Input** vindo do vMix) sem drivers virtuais extras ou sobrecarga de CPU. |
| **`SQLite` embarcado (`Microsoft.Data.Sqlite 10.0.16` + `e_sqlite3 2.1.14`)** | Banco de dados local em arquivo único (`%AppData%/LyricMind/lyricmind.db`, modo WAL, permissão `0600`) | Persistir de forma transacional (segura contra queda de energia) a **memória de aprendizado de transições por música** — acelerando retornos frequentes da igreja (Refrão, Ponte, Início, Final) com teto `+6%`, decaimento de 45 dias e autocorreção imediata. |
| **Base embutida `Bíblia Livre (porbr2018)`** | Catálogo compactado `data/bibles/consultation/porbr2018_biblia_livre.json.gz` (31.101 versículos, CC BY 3.0 BR) | Fornecer **texto auxiliar de consulta** claramente identificado, rastrear a leitura falada do pastor para o **auto-avanço com F9** e garantir a **contagem estrutural de versículos por capítulo** (impedindo fabricar versículos inexistentes) mesmo sem catálogos JSON proprietários instalados. |
| **Arquivos locais `JSON` / `NDJSON`** | `settings.json` (escrita atômica `0600`) e logs `<eventId>.jsonl` / `.eval.json` (pasta configurável no Setup; em pasta personalizada, sempre na subpasta `LyricMind-Logs`) | Manter configurações leves e **logs de auditoria pós-culto separados do banco interno**, fáceis de inspecionar, fazer backup ou apagar sem misturar dados temporários de log com a inteligência do SQLite. |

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
bash scripts/setup_mac_signing.sh        # só na 1ª vez: assinatura fixa, mantém as permissões entre compilações
bash scripts/build_mac_app.sh --install  # instala em /Applications (sem --install, grava em dist/)
open /Applications/LyricMind.app
```

> **Permissões no macOS:** autorize **Microfone** e **Rede Local** para o **LyricMind** em *Ajustes do Sistema → Privacidade e Segurança*.

---

## Como Usar

1. **Configure em `Setup → Conexões & Áudio`:**
   - Escolha a entrada de áudio (`NDI Audio`, USB ou Microfone).
   - Preencha URL (`http://<IP>:<PORTA>`) e Token do **Holyrics API Server**, clique em **Testar Conexão** e **Salvar** (veja [docs/guia_conexao_holyrics.md](docs/guia_conexao_holyrics.md)).
   - Com a conexão salva, o LyricMind sincroniza automaticamente a música ativa do Holyrics a cada 2,5 s.
2. **Teste com segurança em `Setup → Testes & Simulação`:**
   - Use o **player de áudio** (botão **Adicionar áudio**: WAV, MP3 e FLAC, e também M4A/AAC/AIFF no Mac; com pausa, saltos de 10 s e linha do tempo) ou **Simular Texto** acompanhando STT, slides e detecção bíblica no próprio monitor da aba de testes.
3. **Opere na aba `Culto`:**
   - Comece em **`SHADOW MODE`** (amarelo — zero comandos de escrita ao Holyrics) e ative o áudio pelo botão **`● Ativar Áudio`** no topo.
   - O palco alterna automaticamente entre **Louvor** e **Palavra** conforme o áudio (ou por clique no seletor lateral), mantendo controles de repertório, slides, versão bíblica e busca sempre visíveis.
   - Quando estiver seguro, alterne **`SHADOW MODE` → `AO VIVO`** (`Cmd+Shift+S` / `Ctrl+Shift+S`).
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

- **`SHADOW MODE` por padrão**, trava que impede ativar `AO VIVO` sem o Holyrics conectado, atalho protegido `Cmd/Ctrl+Shift+S` e **Kill-Switch (`Espaço`)** imediato.
- **Proteção de rede local (LAN da Igreja):** conexões `http://` são permitidas apenas para endereços locais/privados da cabine (`localhost`, `192.168.x.x`, `10.x.x.x`, `172.16-31.x.x`, VPN/Tailscale `100.64.x.x` e `.local`), bloqueando envio acidental do token em texto aberto para IPs públicos da internet.
- **Processamento 100% local:** nenhum áudio é gravado em disco nem enviado para nuvem/terceiros; configurações e logs locais recebem permissões restritas (`0600`/`0700` em macOS/Linux) e escrita atômica.
- **Token no cofre do sistema:** o token do Holyrics fica no Keychain (macOS) ou protegido por DPAPI (Windows), não no `settings.json` (detalhes em [SECURITY.md](SECURITY.md)).
- **Limpeza de logs restrita:** a retenção e os botões de limpeza só apagam arquivos reconhecidos como logs do LyricMind.
- **Logs opt-in sanitizados:** tokens, credenciais de URL, `Bearer` e chaves são mascarados automaticamente antes de exibir erros ou gravar qualquer NDJSON local.

---

## Licença

**Licença ainda não definida.** Até que uma licença open source seja oficialmente escolhida e adicionada ao repositório (`LICENSE`), todos os direitos permanecem reservados ao autor.
