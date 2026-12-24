# FileBlobEmulator

An emulator for **Azure Blob, Queue and Table Storage** that is built to not lose data. It speaks the same protocol as Azurite and works with the Azure SDKs.

- A write is confirmed only after content and metadata are on disk.
- No background job looks for unused content to delete. Only blocks that were never committed expire, after 7 days, as in Azure.
- It is meant for development and tests on one machine. Do not expose it to the internet.

## Quick Start

```bash
docker run -d --name storage \
  -p 127.0.0.1:10000:10000 -p 127.0.0.1:10001:10001 -p 127.0.0.1:10002:10002 \
  -e BLOB_ACCOUNT_NAME=devstoreaccount1 \
  -e BLOB_ACCOUNT_KEY=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw== \
  -v storage-data:/app/blob-data \
  tieuanhquoc/fileblobemulator:latest
```

## Connect

With the account above and the default ports, the short form works in every Azure SDK and tool:

```
UseDevelopmentStorage=true
```

The long form, for another account or other ports:

```
DefaultEndpointsProtocol=http;AccountName=<name>;AccountKey=<key>;BlobEndpoint=http://127.0.0.1:10000/<name>;QueueEndpoint=http://127.0.0.1:10001/<name>;TableEndpoint=http://127.0.0.1:10002/<name>;
```

## Environment Variables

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

## Persistent Storage

Mount a volume at `/app/blob-data`. Without one, the data is gone when the container is removed. Use one container per volume.

## Upgrading from Earlier Versions

The data format changed. The server does not start on a `blob-data` directory of an earlier version and leaves it untouched. Use an empty directory, and keep the old version if you still need that data.

Requests without credentials worked in earlier versions. They are refused now.

Port 8080 of earlier images still serves blobs.

## Source Code

GitHub: [github.com/tieuanhquoc/FileBlobEmulator](https://github.com/tieuanhquoc/FileBlobEmulator)

## License

Apache License 2.0
