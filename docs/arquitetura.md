# Arquitetura Visual do LyricMind

Este documento apresenta de forma visual a arquitetura atual do **LyricMind** (`.NET 10` + `Avalonia UI 12.2.2` + `Whisper.net 1.9.1`) e detalha a **inteligência de alinhamento, similaridade, roteamento automático e segurança de cabine**.

---

## 1. Fluxo Geral do Sistema (End-to-End)

```mermaid
flowchart LR
    A["Entrada de Áudio Global (Mic / USB / NDI Audio / WAV)"] --> B["SoundFlowAudioCapture (16 kHz mono F32 + RMS + VU)"]
    B --> C["NativeWhisperSession (Whisper.net · Metal/CPU + AGC)"]
    C --> D["TranscriptDeltaExtractor (remove sobreposição e alucinações)"]
    D --> E{"ServiceModeRouter (Louvor ↔ Palavra)"}

    E -->|"Música / Canto"| F["SlideTracker + LiveProjectionRunner"]
    E -->|"Versículo / Comando de Voz"| G["BibleReferenceParser + BibleVoiceCommandParser"]

    F --> H{"Guarda de Segurança (SHADOW / Pausa / Cooldown)"}
    G --> H

    H -->|"AO VIVO"| I["HolyricsClient (HTTP LAN JSON)"]
    H -->|"SHADOW MODE"| J["Simulação Local na UI (0 HTTP de escrita)"]

    I -.->|"Polling somente leitura (2,5s)"| K["Sync Automático (GetCurrentPresentation / GetSong)"]
    D -.-> L["EventAuditRecorder (opt-in NDJSON local)"]
    H -.-> L
    L --> M["Relatório Pós-Culto no Setup (Assertividade Humana)"]
```

---

## 2. Inteligência de Louvor: Similaridade Fuzzy, Anti-Oscilação e F9

O grande desafio em cultos ao vivo é que o STT (mesmo local com Whisper v3 Turbo) raramente devolve 100% das palavras idênticas em mix de banda + voz. Por isso, o **`SlideTracker`** (`src/AgenteMultimidia.Core/Alignment/SlideTracker.cs`) **não busca frase exata** — ele combina múltiplas camadas de inteligência determinística:

```mermaid
flowchart TD
    T["Trecho do Whisper (delta + full)"] --> N["TextNormalizer (remove acentos, pontuação e hífens)"]
    N --> W["Janela Deslizante (últimas palavras cantadas)"]
    W --> S["Cálculo de Similaridade por Slide"]

    subgraph Sim["Motor de Similaridade (Fuzzy + Contexto)"]
        S1["Similaridade por Token (Levenshtein + stem leve)"]
        S2["Tolerância a 1 palavra trocada, ausente ou inserida"]
        S3["Antecipação na Penúltima Cláusula + Abertura do Próximo Slide"]
        S4["Via Expressa de Retorno (2 palavras fortes em Refrão/Ponte/Início/Final/Aprendido · 3–4 palavras demais)"]
        S5["Pesos de Transição Aprendidos no SQLite (teto +6% · meia-vida 45d · autocorreção < 4s)"]
        S6["Desempate por Proximidade em Refrões Duplicados (prioriza próximo/atual)"]
    end

    S --> Sim
    Sim --> M{"Antecipação (padrão) vs Modo Exato?"}

    M -->|"Antecipação (padrão)"| E2["Adianta na penúltima cláusula única (slides 7+ palavras, compensa 0,85 s do Whisper)"]
    M -->|"Modo Exato"| E1["Avança somente ao concluir a linha final ou iniciar o próximo slide"]

    E1 --> G{"Camadas de Proteção"}
    E2 --> G

    subgraph Guard["Proteção contra Erros de Cabine"]
        G1["Anti-Oscilação: bloqueia eco atrasado da cauda (ex.: 4 → 5 → 4), mas permite retorno rápido pelo início único"]
        G2["Confirmação Dupla p/ Saltos Distantes à Frente (evita pular 3 → 13 por ruído)"]
        G3["HOLD em Fala Espontânea (ex.: 'levante as mãos, igreja')"]
        G4["Cooldown de Seleção Manual (relógio único sincronizado)"]
        G5["Rollback em Falha HTTP (mantém índice local fiel ao remoto)"]
    end

    G --> Guard
    Guard -->|"Aprovado"| P["ActionGoToIndex (0-based) · ActionNext só com índices não confiáveis"]
    Guard -->|"Rejeitado"| H["HOLD (mantém slide atual)"]
```

### F9 Inteligente (Instrumental + Recuperação de Descompasso com Busca Global)

```mermaid
stateDiagram-v2
    [*] --> Visivel: Slide ativo na tela
    Visivel --> PausaCurta: Silêncio entre linhas (< limiar)
    PausaCurta --> Visivel: Nova correspondência vocal ou baixa confiança tolerada
    Visivel --> OcultoF9: Silêncio instrumental (10s) OU 3+ chunks fora da letra (>= 3,8s) → SetF9(true)
    OcultoF9 --> BuscaGlobal: Zera viés do slide antigo e varre todos os slides
    BuscaGlobal --> Visivel: Slide encontrado → ActionGoToIndex(alvo) PRIMEIRO, depois SetF9(false)
    OcultoF9 --> Visivel: Seleção manual do operador (reexibe automaticamente)
```

### Banco de Dados Local Embarcado (`lyricmind.db` · SQLite WAL)

```mermaid
flowchart LR
    OP["Culto Ao Vivo (nunca testes/demo)"] -->|"Transição confirmada ou clique manual"| DB["SQLite Local (lyricmind.db · modo WAL · chmod 0600)"]
    OP -->|"Operador corrige IA em < 4s"| PEN["Autocorreção (penaliza A→B, reforça A→C)"]
    PEN --> DB
    DB -->|"Assinatura SHA-256 dos slides + meia-vida 45 dias + teto +6%"| TR["SlideTracker (libera retorno em 2 palavras + desempate)"]
    LOGS["Logs NDJSON (pasta configurável no Setup)"] -.->|"Separados do banco interno"| REP["Relatório Pós-Culto"]
```

---

## 3. Inteligência de Palavra e Roteamento Automático (Louvor ↔ Palavra)

```mermaid
flowchart TD
    IN["Transcrição Whisper (delta + full)"] --> R{"ServiceModeRouter (controle de epoch + concorrência)"}

    R -->|"Detecta referência ou comando de voz"| P1["Aba Palavra"]
    R -->|"Detecta letra da música carregada"| W1["Aba Louvor"]

    subgraph Biblia["Inteligência de Palavra"]
        B1["BibleReferenceParser (66 livros · abreviações · números por extenso 1..176 · memória 3 etapas)"]
        B2["BibleVoiceCommandParser ('próximo versículo', 'volta um' · bloqueia negações e narrativas)"]
        B3["BibleReadingTracker (F9 Backstage: fim da leitura → F9 ON + prepara v+1; se continuar lendo → F9 OFF)"]
        B4["Guarda de Limite (ChapterLimitUnknown impede inventar versículo fora do capítulo)"]
        B5["BiblePreviewService (assíncrono com descarte de resposta obsoleta)"]
        B6["Preview Fiel (LocalJsonBibleTextProvider) ≠ Consulta Separada (Bíblia Livre · CC BY 3.0 BR)"]
        B7["Detecção de Versão (explícita falada + BibleVersionDetector por leitura quando há catálogos)"]
    end

    P1 --> Biblia
    W1 -->|"Se veio da Palavra e há ID real retido"| RE["Reabre música no Holyrics (ShowLyrics com id real)"]
```

### Auto-avanço de Versículos com Delay de Leitura Contínua e Backstage via F9 (`BibleReadingTracker`)

```mermaid
stateDiagram-v2
    [*] --> LendoAtual: Referência aberta (v visível)
    LendoAtual --> LendoAtual: Leitura parcial ou anúncio de referência
    LendoAtual --> JanelaContinua: Fim da leitura de v → ShowVerse(v+1) visível (delay 2,5 s sem piscar F9)
    LendoAtual --> FimCapituloF9: Último versículo do capítulo concluído (SetF9=true sem fabricar v+1)
    JanelaContinua --> LendoAtual: Pastor continua lendo v+1 dentro de 2,5 s (mantém visível sem F9)
    JanelaContinua --> BackstageF9: Pastor comenta outro assunto (>= 1,2 s) ou pausa (>= 2,5 s) → SetF9=true
    BackstageF9 --> BackstageF9: Explicação / outro assunto (igreja limpa, retorno do pastor vê v+1)
    BackstageF9 --> LendoAtual: Pastor retoma leitura de v+1 → SetF9=false (revela instantaneamente)
    BackstageF9 --> LendoAtual: Nova referência explícita, comando de voz ou clique manual (revela novo alvo)
```

> **Observação de validação no Holyrics ao vivo:** o comportamento de manter `F9` oculto na tela da igreja (enquanto permanece visível no retorno/backstage do pastor) ao chamar `SetF9(true)` seguido de `ShowVerse(v+1)` depende da versão/configuração do Holyrics instalado e deve ser validado no primeiro teste real com o projetor.

---

## 4. Auditoria Local por Evento e Assertividade Honesta

```mermaid
flowchart LR
    E1["Whisper Chunk (#corr)"] --> REC["EventAuditRecorder (opt-in · isolamento de falhas I/O)"]
    E2["Slide / Versículo / F9 / Modo (#corr)"] --> REC
    REC --> SAN["Sanitização (remove token= / Bearer / api_key · zero áudio)"]
    SAN --> DISK["NDJSON Local (%AppData%/LyricMind/logs/events/<eventId>.jsonl ou <pasta escolhida>/LyricMind-Logs)"]
    DISK --> REP["Setup → Relatório Pós-Culto"]
    OP["Operador julga linha do tempo (Acerto / Erro / Omissão)"] --> EVAL["<eventId>.eval.json"]
    EVAL --> REP
    REP --> MET["Assertividade = Acertos / Avaliados (separada da similaridade do algoritmo)"]
```

| Conceito | O que representa no LyricMind |
| :--- | :--- |
| **Similaridade do algoritmo** | Pontuação matemática interna do `SlideTracker` — **nunca** exibida como taxa de acerto. |
| **Assertividade avaliada** | Calculada **somente** após julgamento humano (`✓ Acerto`, `✗ Erro`, `⊘ Omissão`), com denominador e não avaliados explícitos. |
| **Enviado (sem retorno)** | Comando HTTP 200 aceito pelo Holyrics em métodos documentados sem retorno (`ShowVerse`, `ActionNext`, `ShowLyrics`, `SetF9`) — distinto de `Simulado (SHADOW)` e `Confirmado` (leitura de retorno). |

### Rastreio de latência por janela

Com a auditoria ligada, cada janela de áudio gera uma linha `WindowTrace` no NDJSON, inclusive as que não têm texto novo. Elas não aparecem na linha do tempo nem nas métricas. O campo `timing` traz milissegundos contados a partir do fim da janela: retorno do reconhecimento (`asrReturnedMs`), decisão (`decidedMs`), envio e resposta HTTP do Holyrics (`sendStartedMs`, `sendFinishedMs`) e se o cooldown segurou a troca (`blockedByCooldown`). A resposta HTTP não prova quando o telão mudou.

`python3 scripts/analisar_latencia.py <evento>.jsonl --inicios inicios.csv` compara as trocas com o início audível de cada slide.

**Reconhecimento:** a letra carregada não é enviada ao Whisper como dica. Em áudio instrumental ele a recitava como se fosse cantada e levava até 3 s por janela. Repetições impossíveis numa janela de 4 s são descartadas.

**Busca pelo áudio:** as pesquisas usam trechos de 2 e 3 palavras, para que uma palavra mal transcrita não estrague todas. Cada tentativa gera uma linha `SongSearch` com o trecho ouvido, as pesquisas enviadas, as músicas comparadas e o motivo da conclusão. Trechos distorcidos somam indícios (até 5 tentativas), e uma troca de música apaga os anteriores. "Amém" solto não conta, e um trecho refeito ("pra dizer", "pra dizer então") substitui o anterior em vez de se somar a ele.

**Cooldown:** logo após uma troca automática, retornos e saltos esperam, mas o avanço ao slide seguinte é aceito se o trecho pertencer claramente a ele. O que foi ouvido nesse intervalo é reavaliado em seguida, mesmo sem palavras novas. Depois de uma escolha manual, nada é trocado até o cooldown acabar.

**Blocos repetidos:** para voltar a um slide cantado há menos de 60 s (ponte, refrão), bastam as duas primeiras palavras dele, se forem exclusivas, ou dois indícios em até 5 s, que podem apontar para slides seguidos. Se a letra traz uma cópia do slide mais adiante, o avanço para ela tem preferência.

---

## 5. Integração HTTP com Holyrics API Server

| Ação Holyrics | Uso no LyricMind | Tipo / Observação |
| :--- | :--- | :--- |
| `GetCurrentPresentation` | Teste de conexão + sincronização automática em 2 níveis (2,5 s) | Somente leitura (`include_slides=false` leve em ticks estáveis; `include_slides=true` ao trocar música) |
| `GetSong` | Fallback de slides e abertura a partir da busca (`{"id": "..."}`) | Somente leitura |
| `SearchLyrics` | Busca manual por título/trecho e busca automática pelo trecho cantado (`{"text": "...", "lyrics": true}`) | Somente leitura (v2.19.0+) |
| `ShowLyrics` | Abrir música pesquisada ou identificada pelo áudio e reabrir música retida ao voltar da Palavra | Escrita (bloqueada em `SHADOW` / Pausa; sem retorno) |
| `ActionNext` / `ActionPrevious` / `ActionGoToIndex` | Navegação de slides (índice 0-based) | Escrita (bloqueada em `SHADOW` / Pausa; sem retorno) |
| `SetF9` | Ocultar/mostrar texto mantendo o slide | Escrita (bloqueada em `SHADOW` / Pausa; sem retorno) |
| `ShowVerse` | Projeção de referência bíblica na versão selecionada | Escrita (bloqueada em `SHADOW` / Pausa; sem retorno) |

> **Limitação conhecida da API do Holyrics:** a documentação oficial não expõe um endpoint para baixar a playlist/repertório configurado do culto do dia; por isso, a aba Louvor exibe o **Repertório da Sessão** (músicas abertas/sincronizadas naquela sessão) junto da busca direta via `SearchLyrics`.

---

## 6. Topologia de Rede Recomendada na Igreja

```mermaid
flowchart LR
    M["Mesa de Som / vMix"] -->|"NDI Virtual Input ou USB"| LM["Mac / PC com LyricMind (Whisper.net 100% offline)"]
    LM -->|"HTTP JSON LAN (ex.: :8091)"| HL["PC da Cabine com Holyrics (API Server)"]
    HL -->|"HDMI / NDI"| T["Telão / Projeção da Igreja"]
```

---

## 7. Camadas do Projeto (.NET 10)

- **`src/AgenteMultimidia.Core`**: núcleo sem dependência de UI ou SO — `Alignment/` (`TextNormalizer`, `SlideTracker`), `Bible/` (`BibleCanon`, `BibleReferenceParser`, `BibleVoiceCommandParser`, `BiblePreviewService`, `BibleVersionDetector`), `Orchestration/` (`LiveProjectionRunner`, `ServiceModeRouter`), `Audit/` (`AuditModels`, `EventAuditRecorder`), `Appearance/` (`ThemePreferenceController`) e `Discovery/` (`SongDiscoveryService`, `SongIdentifier`, `LyricsFormatter`).
- **`src/AgenteMultimidia.Infrastructure`**: `Audio/SoundFlowAudioCapture`, `Stt/NativeWhisperSession` + `TranscriptDeltaExtractor` + `HardwareAdvisor`, `Projection/HolyricsClient`, `Bible/LocalJsonBibleTextProvider` + `LocalConsultationBibleProvider` e `Persistence/JsonSettingsStore` + `JsonlEventAuditStore` + `SqliteSongTransitionStore` (`lyricmind.db`).
- **`src/AgenteMultimidia.Desktop`**: interface Avalonia UI `12.2.2` com menu unificado (**Culto** — palco único que alterna suavemente entre **Louvor** e **Palavra** com controles laterais sempre visíveis — e **Setup** em 3 seções: **Conexões & Áudio + SQLite**, **Testes & Simulação** e **Relatório Pós-Culto**).
- **`tests/AgenteMultimidia.Core.Tests`**: suíte determinística com mocks HTTP, relógio controlado e dados sintéticos (sem tocar credenciais ou API real).
