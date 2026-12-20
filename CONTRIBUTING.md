# Contribuindo com o LyricMind

Obrigado pelo interesse em contribuir! O LyricMind está sendo estruturado para se tornar um projeto open source limpo, modular e fácil de estender pela comunidade de mídia de igrejas.

---

## Pré-requisitos de Desenvolvimento

- **.NET SDK 10.0** (ver [`global.json`](global.json)).
- **macOS** (Apple Silicon ou x64) ou **Windows 10/11**.
- *(Opcional)* **Python 3.9+** apenas para rodar os testes legados da Fase 0.

## Comandos Essenciais

```bash
# Restaurar, compilar (TreatWarningsAsErrors=true) e rodar todos os testes C#
dotnet restore AgenteMultimidia.sln
dotnet build AgenteMultimidia.sln
dotnet test AgenteMultimidia.sln

# Executar a interface desktop
dotnet run --project src/AgenteMultimidia.Desktop/AgenteMultimidia.Desktop.csproj

# Rodar diagnóstico local de microfone + Whisper.net
dotnet run --project src/AgenteMultimidia.Desktop/AgenteMultimidia.Desktop.csproj -- --diag
```

Para os testes legados em Python (enquanto permanecerem no repositório):

```bash
PYTHONPATH=src python3 -m unittest discover -s tests -v
```

---

## Padrões de Código e Organização

- Respeite as regras de [`.editorconfig`](.editorconfig) e [`Directory.Build.props`](Directory.Build.props) (`Nullable=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest`).
- Mantenha `AgenteMultimidia.Core` **livre de dependências de UI ou sistema operacional** — toda regra de alinhamento, parsing bíblico, descoberta e orquestração deve ser testável de forma determinística via xUnit.
- Toda mudança em regras de alinhamento (`SlideTracker`), parser bíblico (`BibleReferenceParser`), extração de delta (`TranscriptDeltaExtractor`) ou cliente de projeção (`HolyricsClient`) deve incluir testes unitários em `tests/AgenteMultimidia.Core.Tests/`.
- **Segurança operacional:** jamais altere o comportamento padrão de iniciar em `ShadowMode = true` nem remova o bloqueio do Kill-Switch (`Pause`).

---

## Como Estender as Interfaces Plugáveis

Os contratos centrais estão em [`src/AgenteMultimidia.Core/Abstractions/Contracts.cs`](src/AgenteMultimidia.Core/Abstractions/Contracts.cs):

1. **Novo software de projeção (ex.: Spresenter, ProPresenter, OpenLP):**
   - Implemente `IProjectionController` em `src/AgenteMultimidia.Infrastructure/Projection/`.
   - Garanta que `ShadowMode = true` bloqueie todas as operações de escrita/alteração de tela.
   - Adicione testes unitários cobrindo `ShadowMode` e o mapeamento de comandos.
2. **Novo motor de transcrição (ex.: Groq, Deepgram em C#):**
   - Implemente `ISttProvider` em `src/AgenteMultimidia.Infrastructure/Stt/`.
   - Nunca armazene chaves de API em código-fonte ou arquivos versionados.
3. **Nova fonte de áudio:**
   - Implemente `IAudioSource` em `src/AgenteMultimidia.Infrastructure/Audio/` entregando áudio 16 kHz mono.

---

## O Que Nunca Enviar em Commits ou Pull Requests

- **Segredos ou credenciais:** chaves de API (`.env`), tokens do Holyrics, arquivos `settings.json` pessoais.
- **Áudios ou gravações de cultos reais:** `.wav`, `.mp3`, `.m4a`, `.vtt` ou qualquer conteúdo em `data/audio/`.
- **Modelos binários pesados:** arquivos `.bin` ou `.gguf` em `models/`.
- **Letras protegidas por direitos autorais:** use apenas letras autorais fictícias ou em domínio público em exemplos e testes (ex.: [`data/examples/exemplo_louvor.txt`](data/examples/exemplo_louvor.txt)).

---

## Status de Licença e Contribuições

A licença open source do projeto ainda não foi definida. Até a inclusão oficial de um arquivo `LICENSE`, todos os direitos permanecem reservados ao autor.
