# Guia Rápido: Conectando o Holyrics ao LyricMind

Passo a passo para ativar o **API Server** do Holyrics no PC da cabine e conectar o **LyricMind** pela rede local — sem instalar nada extra no computador do Holyrics e sem precisar de internet durante o culto.

---

## Pré-requisito de Rede

O computador com o **Holyrics** e o computador com o **LyricMind** (macOS ou Windows) precisam estar na **mesma rede local** (mesmo roteador/switch — evite redes Wi-Fi de visitantes com isolamento de clientes).

---

## Parte 1 — Configurar o Holyrics (PC da Cabine)

### 1. Ativar o API Server
1. No Holyrics, abra **Arquivo → Configurações → API Server** *(ou **Ferramentas → API Server**, conforme a versão)*.
2. Marque **Ativar servidor HTTP**.
3. Anote a **Porta** exibida (geralmente `8080`).

### 2. Gerar e copiar o Token da API
1. Na mesma janela do API Server, clique em **Tokens → Adicionar / Novo Token**.
2. Dê um nome identificador (ex.: `LyricMind`).
3. Libere as permissões de **leitura e controle de apresentação** (músicas, slides, `F9` e Bíblia).
   - Inclua `GetF9` (leitura) além de `SetF9`: ao entrar **AO VIVO**, o LyricMind confere se o texto está oculto no Holyrics.
   - Inclua `SearchLyrics`, `GetSong` e `ShowLyrics`: a busca de músicas (manual e pelo áudio) depende das três.
   - *Nota:* só habilite *Permissão Avançada de Script* se no futuro desejar usar cadastro automático de músicas (`CreateSong`), recurso que também requer *Holyrics Plan*.
4. Copie o token gerado.

### 3. Descobrir o endereço IPv4 local do PC Windows
1. Pressione `Win + R`, digite `cmd` e aperte **Enter**.
2. Execute:
   ```cmd
   ipconfig
   ```
3. Anote o **Endereço IPv4** do adaptador ativo (Ethernet ou Wi-Fi), por exemplo `192.168.x.x`.
   - *Dica:* reserve um IP fixo (DHCP reservation) no roteador para o PC da cabine, evitando que o IP mude entre os cultos.

### 4. Liberar no Firewall do Windows (se solicitado)
Ao ativar o API Server pela primeira vez, caso o Windows exiba um alerta de Firewall para o Holyrics/Java, marque **Redes Privadas** e clique em **Permitir acesso**.

---

## Parte 2 — Configurar o LyricMind (macOS ou Windows)

### 5. Preencher a conexão na aba Setup
Abra o **LyricMind**, acesse a aba **Setup → 3. Projeção (Holyrics)** e preencha:

| Campo no LyricMind | Exemplo de preenchimento |
| :--- | :--- |
| **IP e Porta** | `http://<IP_DO_PC_HOLYRICS>:8080` *(ou `http://127.0.0.1:8080` se rodar na mesma máquina)* |
| **Token do API Server** | *Cole o token copiado no Passo 2* |

> Use `http://` (sem `s`), o IPv4 obtido no Passo 3 e a porta configurada no Passo 1.

### 6. Testar Conexão e Salvar
1. Clique em **Testar Conexão**.
2. Quando o topo exibir **`Holyrics: Conectado ✓`**, clique em **Salvar**.
3. A música aberta no Holyrics passa a sincronizar automaticamente a cada 3 segundos — você também pode clicar em **`↻ Holyrics`** na aba **Louvor** para puxar manualmente.

### 7. Escolher a Entrada de Áudio e Iniciar no Modo Seguro
1. Em **Setup → 1. Entrada de Áudio**, clique em **`↻ Atualizar`** e selecione seu microfone, interface USB ou **`NDI Audio`** *(caso receba o áudio pela rede via NDI Virtual Input, ex.: a partir do vMix)*.
2. Volte para a aba **Louvor** (ou **Palavra**), clique em **`● Microfone`** e valide primeiro em **`SHADOW MODE`** *(amarelo — nada é enviado ao telão)*.
3. Quando estiver confiante na resposta, clique em **`SHADOW MODE`** para alternar para **`AO VIVO`** *(verde)*.

---

## Solução Rápida de Problemas

Se aparecer **“Falha na conexão”**, verifique estes 3 pontos:
1. **IP ou Porta:** confirme no `ipconfig` se o IPv4 mudou e se a porta no Holyrics confere com a configurada no LyricMind.
2. **Firewall / Perfil de Rede:** no Windows, confirme que a conexão está em **Rede Privada** e que a porta do Holyrics está liberada.
3. **Teste pelo navegador:** no computador do LyricMind, tente abrir `http://<IP_DO_PC_HOLYRICS>:<PORTA>` no navegador — se não houver resposta, o bloqueio está na rede ou no Firewall.

---

## Atalhos de Teclado na Cabine

| Tecla | Ação |
| :---: | :--- |
| `Espaço` | **Kill-Switch** — pausa ou retoma a automação da IA imediatamente |
| `→` / `←` | Avança ou volta slide manualmente |
| `R` | Pula direto para o Refrão/Ponte |
| `F9` | Oculta ou mostra o texto no Holyrics (tela limpa mantendo o slide) |
| `S` | Alterna entre `SHADOW MODE` e `AO VIVO` |
