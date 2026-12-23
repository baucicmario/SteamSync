# `references/` — External Reference Repositories (Read-Only)

> **AI agents: STOP.** Everything under `references/BoilR/` is an **external Rust git submodule** (318 files, including its own `.github/`, `.vscode/`, and `Cargo.toml`).
> - Do **not** search it by default, do **not** edit it, and do **not** run git/submodule commands on it.
> - Only read specific files inside it if the user explicitly asks to compare Steam VDF or CRC32 AppID algorithms.

## Contents

- `BoilR/` ([Readme.md](BoilR/Readme.md)) — upstream Rust reference used historically for Steam `shortcuts.vdf`, CRC32 AppID calculation, and SteamGridDB naming conventions. SteamSync implements these natively in C# under `src/SteamSync.Core/`.
