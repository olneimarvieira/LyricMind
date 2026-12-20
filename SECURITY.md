# Política de Segurança — LyricMind

## Armazenamento de Segredos e Credenciais

- **Chaves de API de scripts (`.env`):** o arquivo `.env` é estritamente local e listado em [`.gitignore`](.gitignore). Use apenas [`.env.example`](.env.example) com placeholders ao documentar variáveis.
- **Configurações do App Desktop (`settings.json`):** `JsonSettingsStore` salva as preferências locais (incluindo `HolyricsToken` e eventuais chaves de STT) fora do repositório, na pasta de dados do usuário (`ApplicationData`). **Atenção:** atualmente o arquivo é salvo em JSON legível (texto puro) protegido apenas pelas permissões do sistema operacional; integração futura com Keychain (macOS) / DPAPI (Windows) está planejada.
- **Rotação de chaves:** se qualquer chave de API ou token for exposto acidentalmente em logs, capturas de tela, chats ou histórico Git, revogue e gere uma nova chave imediatamente no painel do provedor ou no Holyrics.

## Boas Práticas em Rede Local (Cabine da Igreja)

- Execute a comunicação com o **Holyrics API Server** exclusivamente em **rede local privada** (nunca exponha a porta do API Server à internet pública).
- No Holyrics, crie um token dedicado ao `LyricMind` com apenas as permissões necessárias (evite liberar permissão avançada de script se você não for usar criação automática de músicas).
- Mantenha **`SHADOW MODE`** ativo durante testes iniciais e valide o atalho **`Espaço` (Kill-Switch)** antes de iniciar o culto.

## Reportando Vulnerabilidades

Como este repositório ainda é privado/local e está em preparação para publicação, reporte qualquer questão de segurança diretamente ao mantenedor antes da abertura pública. Quando o repositório for publicado no GitHub, recomenda-se ativar o recurso **Private Vulnerability Reporting** (GitHub Security Advisories) e atualizar esta seção com o canal oficial de contato.
