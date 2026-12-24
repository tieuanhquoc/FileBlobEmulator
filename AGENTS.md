# Agent guide

An emulator for Azure Blob, Queue and Table Storage in ASP.NET Core, built as an alternative to Azurite that does not lose data.
Build, run, settings and supported features: see `README.md`.

## Where to look, in order

1. **Why something is the way it is, past bugs:** ICM `icm_memory_recall`, topics `context-FileBlobEmulator` and `decisions-FileBlobEmulator`.
2. **Where code lives:** use the table below to pick a file, then grep inside it.
3. **Planned changes:** `plans/`. A plan is not a description of the current code, check its status line first.

Read the real code before editing. If ICM is unavailable, use grep and carry on.

## Code map

The server is `src/services/FileBlobEmulator`. Every request takes the same way: parse, resolve the operation, authorize, handle.

| Part | Location |
|---|---|
| Startup, ports, `/health` | `src/services/FileBlobEmulator/Program.cs` |
| Settings from environment variables | `src/services/FileBlobEmulator/Hosting/ServerOptions.cs` |
| Request pipeline, errors, batch bodies, conditions, CORS | `src/services/FileBlobEmulator/Http/` |
| Account key, SAS, Entra token, permission checks | `src/services/FileBlobEmulator/Auth/` |
| Content files, SQLite, crash recovery | `src/services/FileBlobEmulator/Storage/` |
| Database tables | `src/services/FileBlobEmulator/Storage/Schema.cs` |
| Blob service, one part per group of operations | `src/services/FileBlobEmulator/Blob/` |
| Queue service | `src/services/FileBlobEmulator/Queue/` |
| Table service, `$filter`, typed values | `src/services/FileBlobEmulator/Table/` |
| Import from Azurite | `src/tools/AzuriteImporter/` |
| Tests against the real server process | `tests/FileBlobEmulator.Tests/` |
| Local run profile (ports, dev account) | `src/services/FileBlobEmulator/Properties/launchSettings.json` |
| Published image, Docker Hub page | `Dockerfile`, `DOCKER_HUB_README.md` |
| SDK version, analyzers, rule severities | `global.json`, `Directory.Build.props`, `.editorconfig` |
| APIs that are banned because they can lose stored data | `BannedSymbols.txt` |

## Commands

```bash
dotnet build FileBlobEmulator.sln
dotnet run --project src/services/FileBlobEmulator
dotnet test --project tests/FileBlobEmulator.Tests
docker build -t fileblobemulator .
```

CI only runs CodeQL, it does not run the tests.

## Analyzer rules

- Rules run on every build. Change severities only in `.editorconfig` and write the reason next to them.
- Fix a finding instead of suppressing it. If a suppression is right, use `[SuppressMessage]` with a `Justification`.
- `RS0030` marks code that can truncate or delete stored blobs. Do not add new ones.

## Rules for stored data

- Order of a write: content file to disk, then the database transaction, then the reply. Never reply earlier.
- Content files are never changed. A file is deleted only after the transaction that removed its last reference.
- Do not add a job that scans for unused content and deletes it. That is how Azurite lost data. `UncommittedBlockCleanup` is the only job that deletes, by age, and only blocks that were never committed.
- `EdmType` numbers, ETag ticks and the tables in `Schema.cs` are on disk. Changing them needs a migration.

## Things that are easy to get wrong

- `dotnet run` uses the account and ports in `launchSettings.json`, not the ones in the examples of `README.md`.
- A path that works with curl can still fail with an SDK. SDKs sign the encoded URL and depend on headers. Test with an SDK.
- An operation needs an entry in the operation table of its service. The SAS letters and object types there decide who may call it.
- Unsupported headers that change the meaning of a request are refused. Add support or keep refusing, never ignore them.
- SQLite sorts text by UTF-8 bytes. Use `Utf8Order` when comparing keys in memory.
- macOS resets connections when more than 128 wait on one port, also for Docker ports. Test clients share a transport with a limit, see `ClientDefaults`.
- There are two Dockerfiles. The one in the repo root is published, the one next to the project is the IDE template.
- `README.md` and `DOCKER_HUB_README.md` repeat the same settings and tables. Update both.
