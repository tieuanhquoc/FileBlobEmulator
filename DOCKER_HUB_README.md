# FileBlobEmulator

An emulator for **Azure Blob, Queue and Table Storage** that is built to not lose data. It speaks the same protocol as Azurite and works with the Azure SDKs.

- A write is confirmed only after content and metadata are stored, on disk or in S3 and a database server.
- No background job looks for unused content to delete. Only blocks that were never committed expire, after 7 days, as in Azure.
- Content can be in files or in S3, and metadata in SQLite, PostgreSQL, SQL Server or MySQL.
- It is meant for development and tests with one server. Do not expose it to the internet.

## Quick Start

```bash
docker run -d --name storage \
  -p 127.0.0.1:10000:10000 -p 127.0.0.1:10001:10001 -p 127.0.0.1:10002:10002 \
  -p 127.0.0.1:10003:10003 \
  -e BLOB_ACCOUNT_NAME=devstoreaccount1 \
  -e BLOB_ACCOUNT_KEY=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw== \
  -v storage-data:/app/blob-data \
  tieuanhquoc/fileblobemulator:latest
```

## Connect

With the account above and the default ports, the short form works in the Azure SDKs for .NET, Python and JavaScript:

```
UseDevelopmentStorage=true
```

The long form works everywhere. It is needed for another account, other ports and the SDK for Go:

```
DefaultEndpointsProtocol=http;AccountName=<name>;AccountKey=<key>;BlobEndpoint=http://127.0.0.1:10000/<name>;QueueEndpoint=http://127.0.0.1:10001/<name>;TableEndpoint=http://127.0.0.1:10002/<name>;
```

## Web Page

![Blobs of a container with the preview of a JSON file](https://raw.githubusercontent.com/tieuanhquoc/FileBlobEmulator/master/docs/images/web-page-blobs.png)

Open <http://localhost:10003> and sign in with the account key or a connection string. The page shows and changes containers, blobs, queues and tables: upload and download, metadata, tags, snapshots, SAS links, messages and entities with their types.

- The key is checked by the server and is not kept in the browser. Signing in ends when the server restarts, or after 12 hours without use.
- The page has the rights of the account key. Publish the port only where you would also give out the key, and use HTTPS when others can listen.
- A proxy in front of it has to pass on the `Host` header unchanged. Otherwise the server takes the requests for those of a foreign page and refuses them.
- When Docker publishes the services under other ports, enter those on the *Connection* page. SAS links and copied addresses use them then.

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
| `UI_PORT` | Port of the web page, `off` turns it off | `10003` |
| `LISTEN_ADDRESS` | IP address to listen on | `127.0.0.1` (image: `0.0.0.0`) |
| `HTTPS_CERT_PATH` | PFX or PEM certificate. When set, all ports use HTTPS | none |
| `HTTPS_KEY_PATH` | Private key of a PEM certificate | none |
| `HTTPS_CERT_PASSWORD` | Password of a PFX certificate | none |

### Where Data Is Stored

Content of blobs and everything else (names, properties, queues, tables) are stored in two places that are chosen separately. The defaults need nothing but a directory.

| Variable | Description | Default |
|----------|-------------|---------|
| `CONTENT_STORE` | `disk` or `s3` | `disk` |
| `S3_BUCKET` | Existing bucket, the server does not create one | required for `s3` |
| `S3_PREFIX` | Beginning of all object keys. Every store needs a prefix of its own | none |
| `S3_REGION` | Region of the bucket, `AWS_REGION` works too | required for AWS |
| `S3_ENDPOINT` | URL of a service that is compatible with S3 | AWS |
| `S3_PATH_STYLE` | `true` puts the bucket into the path instead of the host name | `true` with `S3_ENDPOINT`, otherwise `false` |
| `METADATA_STORE` | `sqlite`, `postgres`, `sqlserver` or `mysql` | `sqlite` |
| `METADATA_CONNECTION` | Connection string of the database server. It is never logged | required except for `sqlite` |

Credentials for S3 come from the usual places of the AWS SDK, for example `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY` or the role of the machine.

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

Tried on 2026-12-25 against the Docker image with content on disk and SQLite, using [tests/clients](https://github.com/tieuanhquoc/FileBlobEmulator/tree/master/tests/clients):

| Client | Versions (blobs, queues, tables) |
|--------|----------|
| .NET | 12.30.2, 12.28.2, 12.13.0 |
| Python | 12.31.1, 12.18.2, 12.7.0 |
| JavaScript | 12.34.0, 12.32.0, 13.3.2 |
| Go | 1.8.4, 1.0.1, 1.4.2 |
| Azure CLI | 2.82.0 |

**Not supported:** file shares, Data Lake (`.dfs`), blob versioning, soft delete, object replication, encryption with customer keys, and copying from another server. Requests that depend on an unsupported header are refused instead of being ignored.

## Persistent Storage

Mount a volume at `/app/blob-data`. Without one, the data is gone when the container is removed. Use one container per volume.

With `CONTENT_STORE=s3` and a database server the container keeps nothing itself and needs no volume. Before you use that:

- **No lifecycle rule of the bucket may delete or archive objects**, except `AbortIncompleteMultipartUpload`.
- Every store needs its own database and its own `S3_PREFIX`. Never run a copy of the database with the prefix of the original.
- S3 together with SQLite still needs the volume. Without the SQLite file the names of all blobs are lost.
- SQL Server needs `ALTER DATABASE <name> SET ALLOW_SNAPSHOT_ISOLATION ON` once. MariaDB is not supported.

`docker exec storage dotnet FileBlobEmulator.dll verify` compares metadata and content and changes nothing. The [README on GitHub](https://github.com/tieuanhquoc/FileBlobEmulator#s3-and-database-servers) has the details.

## Upgrading from Earlier Versions

The data format changed. The server does not start on a `blob-data` directory of the version that stored one file per blob, and leaves it untouched. Use an empty directory, and keep the old version if you still need that data.

Requests without credentials worked in earlier versions. They are refused now.

Port 8080 of earlier images still serves blobs.

## Source Code

GitHub: [github.com/tieuanhquoc/FileBlobEmulator](https://github.com/tieuanhquoc/FileBlobEmulator)

## License

Apache License 2.0
