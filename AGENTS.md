# Agent guide

An emulator for Azure Storage (blobs, Data Lake Gen2, file shares, queues, tables) in ASP.NET Core, built as an alternative to Azurite that does not lose data.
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
| One port for all services, by host name or by path | `src/services/FileBlobEmulator/Hosting/Gateway.cs`, `src/services/FileBlobEmulator/Hosting/PathRouting.cs`, `src/services/FileBlobEmulator/Http/Mount.cs` |
| Request pipeline, errors, batch bodies, conditions, CORS | `src/services/FileBlobEmulator/Http/` |
| Account key, SAS, Entra token, permission checks | `src/services/FileBlobEmulator/Auth/` |
| Stores, users, keys of apps, roles, passwords | `src/services/FileBlobEmulator/Auth/`: `Accounts.cs`, `AccountDirectory.cs`, `AccountRepository.cs`. API for the page in `Ui/AccountsApi.cs`, `Ui/SessionApi.cs`, `Ui/UiSessions.cs` |
| Which store a name in the database belongs to | `src/services/FileBlobEmulator/Storage/Metadata/StoreScope.cs` |
| Opening a store, `verify`, reading a store for a command | `src/services/FileBlobEmulator/Storage/` |
| `backup`, `check-backup`, `restore` | `src/services/FileBlobEmulator/Storage/Backup/`, arguments in `Hosting/StoreCommands.cs` |
| Content on disk and in S3, uploads, crash recovery of files | `src/services/FileBlobEmulator/Storage/Content/` |
| Names of objects in S3, buckets of containers | `src/services/FileBlobEmulator/Storage/Content/S3ObjectNames.cs`, `src/services/FileBlobEmulator/Storage/Content/ContentPlaces.cs` |
| Databases: writer thread, readers, one dialect per database, lock against a second server | `src/services/FileBlobEmulator/Storage/Metadata/` |
| Database tables | `src/services/FileBlobEmulator/Storage/Metadata/Schema.cs` |
| Blob service, one part per group of operations | `src/services/FileBlobEmulator/Blob/` |
| Data Lake Gen2, on the blob port and the tables of blobs | `src/services/FileBlobEmulator/Blob/` in `BlobProtocol.Path*.cs`, `PathAccess.cs`, `PathScan.cs` |
| Replacing and deleting blobs with versions, soft delete and legal hold | `src/services/FileBlobEmulator/Blob/BlobRetention.cs` |
| Port of the static website | `src/services/FileBlobEmulator/Blob/WebsiteEndpoint.cs` |
| File share service | `src/services/FileBlobEmulator/Share/` |
| Queue service | `src/services/FileBlobEmulator/Queue/` |
| Table service, `$filter`, typed values | `src/services/FileBlobEmulator/Table/` |
| Port of the web page: signing in, SAS links, passing requests on to the services | `src/services/FileBlobEmulator/Ui/` |
| Web page (React) | `src/web/storage-ui/src/`: `api/` requests, `lib/` logic, `ui/` shared parts, `screens/` |
| Tests of the web page | `src/web/storage-ui/tests/`, in a browser `src/web/storage-ui/e2e/` |
| Migration from Azure, Azurite and S3, in the image as the command `migrate` | `src/tools/StorageMigrator/` |
| Migration in the web page: the server runs that tool as a child process | `src/services/FileBlobEmulator/Ui/MigrationRunner.cs`, `src/services/FileBlobEmulator/Ui/MigrationRun.cs`, other side `src/tools/StorageMigrator/HostedMigration.cs` |
| Tests against the real server process | `tests/FileBlobEmulator.Tests/` |
| Azure SDKs of four languages and the Azure CLI against a running server | `tests/clients/` |
| Local run profile (ports, dev account) | `src/services/FileBlobEmulator/Properties/launchSettings.json` |
| Published image, Docker Hub page, example with S3 and PostgreSQL | `Dockerfile`, `DOCKER_HUB_README.md`, `compose.sample.yml` |
| Building, trying and publishing the image | `.github/workflows/image.yml`, `.github/scripts/try-image.sh`, `.github/scripts/old-docker-seccomp.json` |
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
- Do not add a job that scans for unused content and deletes it. That is how Azurite lost data. `ExpiredDataCleanup` is the only job that deletes, and only what has a time of its own: blocks that were never committed, soft-deleted data and blobs with an expiry.
- `EdmType` numbers, ETag ticks, the tables in `Schema.cs` and the keys of `KeyCodec` are stored. Changing them needs a migration for every database.

## Things that are easy to get wrong

- `dotnet run` uses the account and ports in `launchSettings.json`, not the ones in the examples of `README.md`.
- A path that works with curl can still fail with an SDK. SDKs sign the encoded URL and depend on headers. Test with an SDK.
- What a request is addressed to is decided by `ServerOptions.FindSite`. Do not look at `LocalPort` elsewhere to find the service.
- The names of the gateway need `core.` after the service, because the SDK for Python finds the account only with it.
- With `GATEWAY_ROUTING=path`, SDKs lose the prefix of an address in some places, and what is left is a valid address of a blob. Try every change there with all SDKs of `tests/clients`. File shares have no prefix for that reason.
- With `GATEWAY_ROUTING=path`, the web page and stored content have the same origin. `PathRouting.Isolate` keeps stored pages from using the session.
- An operation needs an entry in the operation table of its service. The SAS letters and object types there decide who may call it.
- A container of another store has the name of the store before its own in the database, such as `kho2/invoices`. Names of the main store have none. Queries take a `ResourceKey` or `StoreScope` instead of a text, so that the store cannot be forgotten.
- The name that a client signs with is the name of a store or of a key, and with `GATEWAY_ROUTING=path` it is the only thing that says which store is meant.
- Rights are checked again when the body of a request has arrived, see `RecheckedBody`, because a client can take any time to send it. What is cached for a store has to depend on `CreationOf`, because a store can be deleted and created again with the same name.
- `BLOB_ACCOUNT_KEY` encrypts the keys of apps in the database. Whoever changes it has to give the old one as `BLOB_ACCOUNT_KEY2` once.
- All windows of a browser share one session. The web page sends the person it shows as `X-Page-User` with every request, and the server refuses it when somebody else is signed in. New ways to send requests need `pageUserHeader` too.
- In the web page, what is the same in every store (users, keys, stores, the migration) belongs to `useServerClient`, everything else to the client of the open store. `lib/rights.ts` only hides buttons, the server decides.
- Only `RequestAuthenticator` decides about access. For a request inside another one, such as a copy source or a part of a batch, pass it the outer `Grant` instead of skipping the check.
- An `x-ms-` header that is not in `KnownHeaders.cs` or in the `Accepts` of its route is refused. Add one only together with the code that acts on it.
- Resolve what a request is about before `RequestAuthenticator` checks it. `/account/name` means a blob in `$root`, see `StorageRequest.AddressRootBlob`.
- A SAS field that limits access and is not enforced belongs in `SasToken.UnsupportedLimits`, so that the token is refused.
- `StorageRequest.Header` treats an empty header as missing. Use `SentHeader` only where empty means to clear what is stored.
- A new table or column has to be in `StoreTables.cs`, or backups leave it out. A test compares them with the database.
- Released content stays for 10 seconds before it is deleted, so that a backup in another process can catch up, see `ReleasedChunks`.
- A table that refers to chunks has to be in `ChunkReferences.cs`. Otherwise content that is still in use can be deleted.
- Every replacement and deletion of a blob goes through `BlobRetention`. Rows whose `snapshot` starts with `~` and a letter are kept ones, see `BlobKeys`.
- Keys sort by UTF-8 bytes in every database. Use `Utf8Order` when comparing them in memory.
- Some columns with keys are binary on database servers, such as `snapshot`. Pass values for them through `db.Key`, also constants.
- SQL is written once in the form of SQLite (`?1`, `LIMIT`) and translated by `SqlDialect`. Quote names that are keywords somewhere, such as `"key"` and `"offset"`.
- The function given to `WriteAsync` can run twice, because a rejected batch is repeated one change at a time. It must not have effects outside the database.
- Do not rely on the number of changed rows that a driver reports for a batch, MySQL reports 0.
- Content is found by its whole `ChunkAddress` (id, place, key), never by the id alone. The key of an object in S3 is stored and must not be computed again, the names are only for people.
- An extent of length 0 is the mark that shows a created directory in S3. `Db.Extents` never returns it, so its text is not taken for content. Only rows with `State.Directory` may have one, because a file would get a second extent at offset 0.
- The web page gets a created folder twice, as an empty blob `docs` with `hdi_isfolder` and as the prefix `docs/`, see `lib/folders.ts`. The server deletes it only when it is empty.
- The web page renames and moves with `x-ms-rename-source` of Data Lake. That finds a blob before the folder of the same name, see `moveEntry` in `api/blobs.ts`.
- A bucket or prefix that a store ever used has a row in `content_places`, and old content stays there. `S3_BUCKET` and the bucket of a container only decide where new content goes.
- A new place is claimed with `store.id` before content goes there. A place whose content is needed and whose `store.id` is missing stops the start.
- A status 404 of S3 does not mean that an object is missing. Use `S3Bucket.IsMissing`.
- Drivers and SDKs throw types they do not document. Around code that only calls them, catch everything instead of a list of types. An exception that leaves the writer or a reader thread ends the server. `Db.IsConnectionFailure` is the one place that tells a broken connection from a refused statement.
- Work that can take longer than a few seconds before the writer thread runs, such as an upgrade, belongs in `WriterLease.HoldDuring`. Otherwise a second server takes this one for dead and takes over.
- macOS resets connections when more than 128 wait on one port, also for Docker ports. Test clients share a transport with a limit, see `ClientDefaults`.
- The repository allows only actions of GitHub in workflows. Use the commands of the runner instead of others.
- There are two Dockerfiles. The one in the repo root is published, the one next to the project is the IDE template. Do not base the published one on Alpine, its C library cannot write files on an old Docker.
- The server serves the copy of the web page in its output folder. After a change run `pnpm build`, then `dotnet build`, or use `pnpm dev`. `test:e2e` needs both builds too.
- `components/`, `hooks/`, `styles/` and `utils/` of the web page are copied from Untitled UI. Note changes in `src/web/storage-ui/src/components/README.md`, and never copy from its PRO version.
- The web page does not use the Azure SDK for tables, because it reads a Double such as 3.0 as Int32 and would save it as one. Use `api/entity.ts`.
- Read the query of the web page's address with `lib/use-address.ts`. The hook of wouter decodes it twice and mixes up blobs such as `a%20b` and `a b`.
- In the web page, everything that works with folders and files takes a `FileStore` of `lib/file-store.ts`, which is a container or a file share. Do not call `api/blobs.ts` or `api/shares.ts` from shared screens.
- The page uploads a file of more than 4 MiB to a share under a temporary name that ends with `.uploading` and renames it at the end. The service creates a file with its full size first, so a stopped upload would otherwise leave zeros in place of the old content.
- `UiEndpoint` gives every request of the page the host `localhost`. An address inside a request, such as the source of a rename in a share, has to say the same.
- The ports speak only HTTP/1.1. With HTTP/2 a browser sends header names in lower case, which would change the names of metadata.
- The server and `StorageMigrator --hosted` talk in lines of JSON. Keys go only through the input, never through arguments or variables, and the tool gets none of the server's own variables. The end of its input means to stop.
- Others use the target while `StorageMigrator` writes to it. Every write and deletion there needs the ETag that it was decided on, and settings go through `Settings.CopyAsync`. What takes several steps carries `Journal.Mark` until it is complete. The mark does not prove that nobody has added anything, and a snapshot does not change the ETag, so compare the content and the snapshots before deleting.
- The build of the server puts the tool into `migrator/` in its output, with its own libraries. Never reference the tool from the server, that would mix the two.
- The Azure SDK for .NET loses the account in the path of an address with a host name and a port other than 10000 to 10004. `SourceAddress.CheckPath` refuses those.
- With the path prefix of the UI port, Azure SDK clients read account, container and blob names from their URL wrongly. Never use `client.name` there.
- The pictures in `docs/images/` show the web page. Docker Hub loads them from the `master` branch.
- `README.md` and `DOCKER_HUB_README.md` repeat the same settings and tables. Update both.
