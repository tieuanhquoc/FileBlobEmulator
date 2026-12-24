# FileBlobEmulator

[![License](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Vulnerabilities](https://sonarcloud.io/api/project_badges/measure?project=tieuanhquoc_FileBlobEmulator&metric=vulnerabilities)](https://sonarcloud.io/summary/new_code?id=tieuanhquoc_FileBlobEmulator)
[![CodeQL Advanced](https://github.com/tieuanhquoc/FileBlobEmulator/actions/workflows/codeql.yml/badge.svg)](https://github.com/tieuanhquoc/FileBlobEmulator/actions/workflows/codeql.yml)

An emulator for Azure Blob, Queue and Table Storage. It speaks the same protocol as Azurite and is built to not lose data:

- A write is confirmed only after content and metadata are on disk.
- Committed content is deleted only by the request that removes its last reference. No job looks for unused content.
- The one thing that expires is blocks that were uploaded but never committed, 7 days after the last block of that blob, as in Azure.
- Files left over from a crash are moved to `quarantine/`, not deleted.
- The server refuses to start when the database and the content directory do not belong together.

It is meant for development and tests on one machine. Do not expose it to the internet.

## Quick Start

### Run with Docker

```bash
docker run -d --name storage \
  -p 127.0.0.1:10000:10000 -p 127.0.0.1:10001:10001 -p 127.0.0.1:10002:10002 \
  -e BLOB_ACCOUNT_NAME=devstoreaccount1 \
  -e BLOB_ACCOUNT_KEY=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw== \
  -v storage-data:/app/blob-data \
  tieuanhquoc/fileblobemulator:latest
```

### Run from Source

Needs the .NET 10 SDK. The account and the ports for this are in `src/services/FileBlobEmulator/Properties/launchSettings.json`.

```bash
dotnet run --project src/services/FileBlobEmulator
```

### Connect

With the account above and the default ports, the short form works in every Azure SDK and tool:

```
UseDevelopmentStorage=true
```

The long form, for another account or other ports:

```
DefaultEndpointsProtocol=http;AccountName=<name>;AccountKey=<key>;BlobEndpoint=http://127.0.0.1:10000/<name>;QueueEndpoint=http://127.0.0.1:10001/<name>;TableEndpoint=http://127.0.0.1:10002/<name>;
```

```csharp
using Azure.Storage.Blobs;

var container = new BlobContainerClient("UseDevelopmentStorage=true", "mycontainer");
await container.CreateIfNotExistsAsync();
await container.GetBlobClient("myblob.txt").UploadAsync(BinaryData.FromString("Hello, World!"));
```

In Storage Explorer, choose *Local storage emulator*, or *Storage account or service* with the connection string.

## Settings

All settings are environment variables.

| Variable | Description | Default |
|----------|-------------|---------|
| `BLOB_ACCOUNT_NAME` | Storage account name | required |
| `BLOB_ACCOUNT_KEY` | Base64-encoded account key | required |
| `BLOB_ACCOUNT_KEY2` | Second key that is accepted too, for changing keys without an interruption | none |
| `BLOB_ROOT` | Data directory | `blob-data` (image: `/app/blob-data`) |
| `BLOB_PORTS` | Ports of the blob service, comma-separated | `10000` (image: `10000,8080`) |
| `QUEUE_PORTS` | Ports of the queue service | `10001` |
| `TABLE_PORTS` | Ports of the table service | `10002` |
| `LISTEN_ADDRESS` | IP address to listen on | `127.0.0.1` (image: `0.0.0.0`) |
| `HTTPS_CERT_PATH` | PFX or PEM certificate. When set, all ports use HTTPS | none |
| `HTTPS_KEY_PATH` | Private key of a PEM certificate | none |
| `HTTPS_CERT_PASSWORD` | Password of a PFX certificate | none |

`GET /health` answers `ok` when the server is ready.

## What Is Supported

| Service | Supported |
|---------|-----------|
| Blob | Block, append and page blobs, ranges, conditions, metadata, index tags, snapshots, leases, copy, tiers, batch, public containers, CORS, stored access policies |
| Queue | Queues, messages, visibility timeouts, time to live, stored access policies |
| Table | Tables, entities, `$filter`, `$select`, `$top`, continuation, entity group transactions, stored access policies |

| Connection | Notes |
|------------|-------|
| Connection string or account key | Signature is checked (SharedKey and SharedKeyLite) |
| Account SAS, service SAS, user delegation SAS | Signature, permissions, times and protocol are checked. The IP range `sip` is not |
| Entra ID token | Needs HTTPS. Only lifetime, issuer and audience are checked, **not the signature**, so any token of that form gets full access |
| No credentials | Refused, except for reading containers with public access |

**Not supported:** file shares, Data Lake (`.dfs`), blob versioning, soft delete, object replication, encryption with customer keys, and copying from another server. Requests that depend on an unsupported header are refused instead of being ignored.

## Data Directory

| Path | Content |
|------|---------|
| `metadata.db` | SQLite database with everything except blob content |
| `chunks/` | Blob content in files that are never changed after they were written |
| `incoming/` | Uploads in progress. What a crash leaves here goes to `quarantine/` |
| `quarantine/` | Files that no blob refers to after a crash. Safe to delete once nothing is missing |

- Use one server per directory. A second one refuses to start.
- To back up, stop the server and copy the whole directory. Copying only the database or only `chunks/` gives a directory the server refuses.
- Blob names do not appear as file names, because copies and snapshots share content.

## Upgrading from Earlier Versions

The data format changed. The server does not start on a `blob-data` directory of an earlier version and leaves it untouched. Use an empty directory, and keep the old version if you still need that data.

Requests without credentials worked in earlier versions. They are refused now.

## Import from Azurite

The importer copies blobs, snapshots, queues and tables from a running Azurite to a running FileBlobEmulator. Every blob is read back and compared.

```bash
export IMPORT_SOURCE="<connection string of Azurite>"
export IMPORT_TARGET="<connection string of FileBlobEmulator>"
dotnet run --project src/tools/AzuriteImporter
```

- Blobs that Azurite can no longer read are listed as `NOT COPIED` and the rest is copied. The exit code is 2 when something is missing.
- Data that already exists in the target is compared, not replaced. `--overwrite` replaces it.
- Work on a copy: stop Azurite, copy its whole data directory including the database, and start Azurite on the copy. Its garbage collection runs at startup and can delete content.
- Queue messages have to be received to be read. They are hidden for up to 10 minutes in the source, and their dequeue count goes up.
- Not copied: leases, uncommitted blocks, service settings such as CORS, and entities with `NaN` or infinite numbers, which the .NET client cannot write. Timestamps and ETags are new.

## Development

```bash
dotnet build FileBlobEmulator.sln
dotnet test --project tests/FileBlobEmulator.Tests
```

The tests start the real server on free ports with a temporary directory, use the Azure SDKs, and kill the server while it writes. To run the protocol tests against another server, for example Azurite, set `TEST_ENDPOINTS` to `blob-url,queue-url,table-url`.

Every build runs the .NET, Meziantou and banned-API analyzers. Packages are set in `Directory.Build.props`, severities in `.editorconfig`, and APIs that can lose stored data in `BannedSymbols.txt`.

Logs go to the console and to `logs/blobserver-<date>.log` as JSON. Files are kept for 14 days.

## License

Apache License 2.0 - See [LICENSE](LICENSE) for details.
