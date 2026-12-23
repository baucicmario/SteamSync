# SteamSync.Core.Tests

> **AI agents:** Read [CONTEXT.md](CONTEXT.md) for the mandatory isolation rules, full 26-file test index, and benchmark commands. Root rules: [../../AGENTS.md](../../AGENTS.md).

Isolated xUnit suite (`net10.0-windows10.0.17763.0`) covering `src/SteamSync.Core` and ViewModel/workflow behavior in `src/SteamSync.UI`.

## Quick Run (Windows PowerShell)

```powershell
dotnet build SteamSync.sln -c Release
dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --nologo
```

## Safety Guarantee

Tests run strictly against temporary directories, isolated SQLite databases, in-memory loggers (`new SyncLogger(false)`), and fake HTTP/process handlers — no real Steam installations, `%AppData%\SteamSync\`, live processes, or network calls.

## More Info

- Complete file index, focused filter examples & opt-in benchmark env vars: [CONTEXT.md](CONTEXT.md)
- Performance baselines & reproduction guide: [../../docs/PERFORMANCE.md](../../docs/PERFORMANCE.md)
