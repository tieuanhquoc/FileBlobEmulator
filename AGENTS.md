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
| Opening a store, deleting released content, `verify` | `src/services/FileBlobEmulator/Storage/` |
| Content on disk and in S3, uploads, crash recovery of files | `src/services/FileBlobEmulator/Storage/Content/` |
| Databases: writer thread, readers, one dialect per database, lock against a second server | `src/services/FileBlobEmulator/Storage/Metadata/` |
| Database tables | `src/services/FileBlobEmulator/Storage/Metadata/Schema.cs` |
| Blob service, one part per group of operations | `src/services/FileBlobEmulator/Blob/` |
| Queue service | `src/services/FileBlobEmulator/Queue/` |
| Table service, `$filter`, typed values | `src/services/FileBlobEmulator/Table/` |
| Port of the web page: signing in, SAS links, passing requests on to the services | `src/services/FileBlobEmulator/Ui/` |
| Web page (React) | `src/web/storage-ui/src/`: `api/` requests, `lib/` logic, `ui/` shared parts, `screens/` |
| Tests of the web page | `src/web/storage-ui/tests/`, in a browser `src/web/storage-ui/e2e/` |
| Import from Azurite | `src/tools/AzuriteImporter/` |
| Tests against the real server process | `tests/FileBlobEmulator.Tests/` |
| Azure SDKs of four languages and the Azure CLI against a running server | `tests/clients/` |
| Local run profile (ports, dev account) | `src/services/FileBlobEmulator/Properties/launchSettings.json` |
| Published image, Docker Hub page, example with S3 and PostgreSQL | `Dockerfile`, `DOCKER_HUB_README.md`, `compose.sample.yml` |
| SDK version, analyzers, rule severities | `global.json`, `Directory.Build.props`, `.editorconfig` |
| APIs that are banned because they can lose stored data | `BannedSymbols.txt` |

## Commands

```bash
dotnet build FileBlobEmulator.sln
dotnet run --project src/services/FileBlobEmulator
dotnet test --project tests/FileBlobEmulator.Tests
dotnet run --project src/services/FileBlobEmulator -- verify
corepack pnpm --dir src/web/storage-ui build
corepack pnpm --dir src/web/storage-ui test
corepack pnpm --dir src/web/storage-ui test:e2e
docker build -t fileblobemulator .
```

CI runs CodeQL, a build where every warning is an error, the tests of the web page, and the tests on disk and SQLite, which is what they use without variables. A change in `src/services/FileBlobEmulator/Storage/` or in SQL also needs the other databases and S3, see *Development* in `README.md`.

## Analyzer rules

- Rules run on every build. Change severities only in `.editorconfig` and write the reason next to them.
- Fix a finding instead of suppressing it. If a suppression is right, use `[SuppressMessage]` with a `Justification`.
- `RS0030` marks code that can truncate or delete stored blobs. Do not add new ones.

## Rules for stored data

- Order of a write: content to disk or S3, then the database transaction, then the reply. Never reply earlier.
- Content is never changed. A file or object is deleted only after the transaction that removed its last reference.
- When it is unknown whether a commit took effect, keep the content and report an error. Never guess.
- Do not add a job that scans for unused content and deletes it. That is how Azurite lost data. `UncommittedBlockCleanup` is the only job that deletes, by age, and only blocks that were never committed.
- `EdmType` numbers, ETag ticks, the tables in `Schema.cs` and the keys of `KeyCodec` are stored. Changing them needs a migration for every database.

## Things that are easy to get wrong

- `dotnet run` uses the account and ports in `launchSettings.json`, not the ones in the examples of `README.md`.
- A path that works with curl can still fail with an SDK. SDKs sign the encoded URL and depend on headers. Test with an SDK.
- An operation needs an entry in the operation table of its service. The SAS letters and object types there decide who may call it.
- Only `RequestAuthenticator` decides about access. For a request inside another one, such as a copy source or a part of a batch, pass it the outer `Grant` instead of skipping the check.
- Unsupported headers that change the meaning of a request are refused. Add support or keep refusing, never ignore them.
- Keys sort by UTF-8 bytes in every database. Use `Utf8Order` when comparing them in memory.
- SQL is written once in the form of SQLite (`?1`, `LIMIT`) and translated by `SqlDialect`. Quote names that are keywords somewhere, such as `"key"` and `"offset"`.
- The function given to `WriteAsync` can run twice, because a rejected batch is repeated one change at a time. It must not have effects outside the database.
- Do not rely on the number of changed rows that a driver reports for a batch, MySQL reports 0.
- A status 404 of S3 does not mean that an object is missing. Use `S3Bucket.IsMissing`.
- Drivers and SDKs throw types they do not document. Around code that only calls them, catch everything instead of a list of types. An exception that leaves the writer or a reader thread ends the server. `Db.IsConnectionFailure` is the one place that tells a broken connection from a refused statement.
- macOS resets connections when more than 128 wait on one port, also for Docker ports. Test clients share a transport with a limit, see `ClientDefaults`.
- There are two Dockerfiles. The one in the repo root is published, the one next to the project is the IDE template.
- The server serves the copy of the web page in its output folder. After a change run `pnpm build`, then `dotnet build`, or use `pnpm dev`. `test:e2e` needs both builds too.
- `components/`, `hooks/`, `styles/` and `utils/` of the web page are copied from Untitled UI. Note changes in `src/web/storage-ui/src/components/README.md`, and never copy from its PRO version.
- The web page does not use the Azure SDK for tables, because it reads a Double such as 3.0 as Int32 and would save it as one. Use `api/entity.ts`.
- Read the query of the web page's address with `lib/use-address.ts`. The hook of wouter decodes it twice and mixes up blobs such as `a%20b` and `a b`.
- The ports speak only HTTP/1.1. With HTTP/2 a browser sends header names in lower case, which would change the names of metadata.
- With the path prefix of the UI port, Azure SDK clients read account, container and blob names from their URL wrongly. Never use `client.name` there.
- The pictures in `docs/images/` show the web page. Docker Hub loads them from the `master` branch.
- `README.md` and `DOCKER_HUB_README.md` repeat the same settings and tables. Update both.
