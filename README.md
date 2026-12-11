# 67 Clipping

Discord-authenticated clip sharing website (Cloudflare Workers + D1 + R2) and Windows instant-replay clipper desktop app.

## Structure
- `src/worker.js` — Cloudflare Worker serving the web UI, Discord OAuth2, desktop app login (`/auth/app-login`), clip uploads (`/api/clips`), and public Discord-embed share pages (`/c/:id`).
- `schema.sql` — Cloudflare D1 database schema (`users`, `clips`).
- `wrangler.toml` — Cloudflare Worker & D1/R2 bindings configuration.
- `app/67Clipping` — .NET 8 WPF Windows desktop replay clipper app.

## Building the Windows App
```powershell
dotnet build app/67Clipping/67Clipping.csproj -c Release
dotnet publish app/67Clipping/67Clipping.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

The desktop app uses `ffmpeg.exe` (installed via `winget install Gyan.FFmpeg` or placed next to `67Clipping.exe`).
