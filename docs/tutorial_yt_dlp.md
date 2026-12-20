# Tutorial Rápido: Baixar Áudio, Vídeo e Legendas com `yt-dlp`

O **`yt-dlp`** é uma ferramenta de linha de comando gratuita e muito usada para baixar vídeos, extrair apenas o áudio e salvar legendas/transcrições (inclusive automáticas) do YouTube e de centenas de outros sites.

> **Nota:** use apenas em conteúdos seus, da sua igreja ou com permissão de uso.

---

## 1. Instalação (Mac e Windows)

### Usando o ambiente Python já criado nesta pasta (Mac)
```bash
/usr/local/bin/python3.13 -m venv .venv
.venv/bin/pip install --upgrade yt-dlp
```

### No Windows (PowerShell)
```powershell
python -m venv .venv
.venv\Scripts\pip install --upgrade yt-dlp
```

### Dica sobre `ffmpeg` (opcional, mas recomendado)
Sem o `ffmpeg`, o `yt-dlp` baixa no formato original (ex.: `.webm`, `.m4a`). Com o `ffmpeg`, ele consegue converter direto para `.mp3` ou `.wav` e juntar vídeo + áudio em alta resolução.
- **Mac (com Homebrew):** `brew install ffmpeg`
- **Windows (com winget):** `winget install Gyan.FFmpeg`

### Dica de SSL no Mac (Python instalado do python.org)
Se aparecer o erro `CERTIFICATE_VERIFY_FAILED`, prefixe o comando com o pacote de certificados do próprio macOS:
```bash
SSL_CERT_FILE=/etc/ssl/cert.pem .venv/bin/yt-dlp ...
```

---

## 2. Comandos Mais Úteis

> No Mac (`zsh`), **sempre coloque o link entre aspas simples** (`'...'`), porque o `?` e o `&` da URL podem confundir o terminal.

### Baixar um vídeo na melhor qualidade
```bash
SSL_CERT_FILE=/etc/ssl/cert.pem .venv/bin/yt-dlp 'https://www.youtube.com/watch?v=ID_DO_VIDEO'
```

### Baixar apenas o áudio (formato original, sem `ffmpeg`)
```bash
SSL_CERT_FILE=/etc/ssl/cert.pem .venv/bin/yt-dlp -f bestaudio 'https://www.youtube.com/watch?v=ID_DO_VIDEO'
```

### Baixar apenas o áudio convertido para MP3 (requer `ffmpeg`)
```bash
SSL_CERT_FILE=/etc/ssl/cert.pem .venv/bin/yt-dlp -x --audio-format mp3 'https://www.youtube.com/watch?v=ID_DO_VIDEO'
```

### Baixar apenas o áudio em WAV 16 kHz mono (ideal para transcrição/IA, requer `ffmpeg`)
```bash
SSL_CERT_FILE=/etc/ssl/cert.pem .venv/bin/yt-dlp -x --audio-format wav \
  --postprocessor-args "ffmpeg:-ar 16000 -ac 1" \
  'https://www.youtube.com/watch?v=ID_DO_VIDEO'
```

### Baixar apenas as legendas/transcrição em português (sem baixar o vídeo)
```bash
SSL_CERT_FILE=/etc/ssl/cert.pem .venv/bin/yt-dlp --skip-download \
  --write-subs --write-auto-subs \
  --sub-langs pt,pt-BR,pt-orig --sub-format vtt \
  'https://www.youtube.com/watch?v=ID_DO_VIDEO'
```

### Escolher pasta e nome do arquivo (`-o`)
```bash
SSL_CERT_FILE=/etc/ssl/cert.pem .venv/bin/yt-dlp -f bestaudio \
  -o 'data/audio/exemplo_audio.%(ext)s' \
  'https://www.youtube.com/watch?v=ID_DO_VIDEO'
```

### Baixar apenas um trecho específico (requer `ffmpeg`)
```bash
SSL_CERT_FILE=/etc/ssl/cert.pem .venv/bin/yt-dlp -f bestaudio \
  --download-sections '*10:00-15:30' \
  'https://www.youtube.com/watch?v=ID_DO_VIDEO'
```

### Listar os formatos disponíveis antes de baixar (`-F`)
```bash
SSL_CERT_FILE=/etc/ssl/cert.pem .venv/bin/yt-dlp -F 'https://www.youtube.com/watch?v=ID_DO_VIDEO'
```

---

## 3. Manter atualizado
O YouTube muda com frequência. Se o download parar de funcionar, atualize:
```bash
.venv/bin/pip install --upgrade yt-dlp
```
