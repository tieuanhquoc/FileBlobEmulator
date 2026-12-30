# FileBlobEmulator

An emulator for **Azure Storage** (blobs, Data Lake Gen2, file shares, queues and tables) that is built to not lose data. It speaks the same protocol as Azurite and works with the Azure SDKs.

- A write is confirmed only after content and metadata are stored, on disk or in S3 and a database server.
- No background job looks for unused content to delete. Only blocks that were never committed expire, after 7 days as in Azure, and what you gave a time yourself, such as the days of soft delete.
- Content can be in files or in S3, and metadata in SQLite, PostgreSQL, SQL Server or MySQL.
- It is meant for development and tests with one server. Do not expose it to the internet.

## Quick Start

```bash
docker run -d --name storage \
  -p 127.0.0.1:10006:10006 \
  -e GATEWAY_URL=http://storage.localhost:10006 \
  -e BLOB_ACCOUNT_NAME=devstoreaccount1 \
  -e BLOB_ACCOUNT_KEY=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw== \
  -v storage-data:/app/blob-data \
  ghcr.io/tieuanhquoc/fileblobemulator:latest
```

One port serves everything, and the host name selects the service, as in Azure. <http://storage.localhost:10006> shows the web page.

`docker ps` also lists `10000-10005/tcp`. Without an arrow, these are only the ports that the image knows, and they are not reachable from your computer.

## Connect

```
DefaultEndpointsProtocol=http;AccountName=<name>;AccountKey=<key>;BlobEndpoint=http://<name>.blob.core.storage.localhost:10006;QueueEndpoint=http://<name>.queue.core.storage.localhost:10006;TableEndpoint=http://<name>.table.core.storage.localhost:10006;FileEndpoint=http://<name>.file.core.storage.localhost:10006;
```

This connection string works in all Azure SDKs and the Azure CLI. The *Connection* page of the web page shows it ready to copy, without the key. The address for Data Lake is `http://<name>.dfs.core.storage.localhost:10006`.

Names that end in `.localhost` lead to your own computer in every browser, on macOS and on most Linux systems. Where an application does not find them, for example on Windows or in another container, use the ports below.

### One Port per Service

Applications that use `UseDevelopmentStorage=true`, or are set up for Azurite, expect every service on a port of its own. These ports are always there. Publish the ones you need, in addition to the gateway or instead of it:

| Port | Service | Address |
|------|---------|---------|
| 10000 | Blobs and Data Lake | `http://127.0.0.1:10000/<name>` |
| 10001 | Queues | `http://127.0.0.1:10001/<name>` |
| 10002 | Tables | `http://127.0.0.1:10002/<name>` |
| 10003 | Web page | `http://localhost:10003` |
| 10004 | File shares | `http://127.0.0.1:10004/<name>` |
| 10005 | Static website | `http://localhost:10005` |

For example `-p 127.0.0.1:10000:10000 -p 127.0.0.1:10001:10001 -p 127.0.0.1:10002:10002`. Then this is enough in the SDKs for .NET, Python and JavaScript, with the account above:

```
UseDevelopmentStorage=true
```

File shares, another account and the SDK for Go need the addresses of the table in the connection string. A container in the same Docker network reaches the ports without publishing them, for example `http://storage:10000/<name>`.

## Web Page

![Blobs of a container with the preview of a JSON file](https://raw.githubusercontent.com/tieuanhquoc/FileBlobEmulator/master/docs/images/web-page-blobs.png)

Open <http://storage.localhost:10006>, or <http://localhost:10003> without a gateway, and sign in with the account key or a connection string. The page shows and changes containers, file shares, queues and tables. Files and folders can be uploaded, downloaded, previewed, renamed and moved, blobs also to another container. It edits metadata and tags of blobs, takes snapshots, makes SAS links, and shows messages and entities with their types. It can also [copy another storage service](#migrate-from-azure-azurite-or-s3) to this one.

- People can sign in with a name and a password instead, and then only see and do what [their role](#stores-users-and-permissions) allows.
- The key and the password are checked by the server and are not kept in the browser. Signing in ends when the server restarts, or after 12 hours without use.
- Whoever has the account key can do everything here. Use HTTPS when others can listen.
- A proxy in front of it has to pass on the `Host` header unchanged. Otherwise the server takes the requests for those of a foreign page and refuses them.
- Without a gateway, when Docker publishes the services under other ports, enter those on the *Connection* page. SAS links and copied addresses use them then.

## Stores, Users and Permissions

The account key opens everything. Under *Administration* in the web page, a server admin can add:

- **Stores**, which keep data apart like several storage accounts. Two stores can both have a container `invoices`.
- **Users**, who sign in to the web page with a name and a password.
- **Apps and keys** for connection strings. The name of the key takes the place of the account name, and the page shows the complete string. A key can be deleted without affecting the others.

A role is given for a whole store, for one container, file share, queue or table, or for all names that begin the same, such as `project-a-*`:

| Role | Can |
|------|-----|
| Reader | List and read |
| Writer | Also add, change, rename and delete what is inside |
| Manager | Also create and delete containers, file shares, queues and tables with these names, and change their settings |
| Server admin | Everything in every store, stores and users, choosing buckets and *Migrate* |

Without a role there is no access. The [README on GitHub](https://github.com/tieuanhquoc/FileBlobEmulator#stores-users-and-permissions) has the limits, and tells how to change the account key without losing the keys of apps.

## Environment Variables

| Variable | Description | Default |
|----------|-------------|---------|
| `BLOB_ACCOUNT_NAME` | Name of the main store, which is what Azure calls a storage account | required |
| `BLOB_ACCOUNT_KEY` | Base64-encoded account key. It opens [every store](#stores-users-and-permissions) with full access | required |
| `BLOB_ACCOUNT_KEY2` | Second key that is accepted too, for [changing the key](https://github.com/tieuanhquoc/FileBlobEmulator#changing-the-account-key) without an interruption | none |
| `BLOB_ROOT` | Data directory | `blob-data` (image: `/app/blob-data`) |
| `BLOB_PORTS` | Ports of the blob service, comma-separated | `10000` (image: `10000,8080`) |
| `QUEUE_PORTS` | Ports of the queue service | `10001` |
| `TABLE_PORTS` | Ports of the table service | `10002` |
| `FILE_PORTS` | Ports of the file share service | `10004` |
| `UI_PORT` | Port of the web page, `off` turns it off | `10003` |
| `UI_MIGRATION` | Lets the web page [copy another storage service](#migrate-from-azure-azurite-or-s3) to this one, `off` turns it off | `on` |
| `WEB_PORT` | Port of the [static website](https://github.com/tieuanhquoc/FileBlobEmulator#static-website), `off` turns it off | `10005` |
| `GATEWAY_URL` | Address under which one port serves everything, see [One Domain](https://github.com/tieuanhquoc/FileBlobEmulator#one-domain-for-everything) | none, the gateway is off |
| `GATEWAY_PORT` | Port of the gateway, needs `GATEWAY_URL` | `10006` |
| `GATEWAY_ROUTING` | `host` tells the services apart by the host name, `path` by the path, so that [a single name](https://github.com/tieuanhquoc/FileBlobEmulator#with-a-single-name) is enough | `host` |
| `ENTRA_TOKENS` | `false` refuses Entra ID tokens on all ports, `true` accepts them | `true`. With `GATEWAY_URL`, users, apps or a second store `false` |
| `BLOB_VERSIONING` | `true` keeps the old version of every blob that is changed or deleted | `false` |
| `CONTAINER_RETENTION_DAYS` | Days during which a deleted container can be restored, up to 365 | `0` |
| `LISTEN_ADDRESS` | IP address to listen on | `127.0.0.1` (image: `0.0.0.0`) |
| `HTTPS_CERT_PATH` | PFX or PEM certificate. When set, all ports use HTTPS | none |
| `HTTPS_KEY_PATH` | Private key of a PEM certificate | none |
| `HTTPS_CERT_PASSWORD` | Password of a PFX certificate | none |

### Where Data Is Stored

Content of blobs and everything else (names, properties, queues, tables) are stored in two places that are chosen separately. The defaults need nothing but a directory.

| Variable | Description | Default |
|----------|-------------|---------|
| `CONTENT_STORE` | `disk` or `s3` | `disk` |
| `S3_BUCKET` | Existing bucket, the server does not create one. Containers can use another one, chosen in the web page | required for `s3` |
| `S3_PREFIX` | Folder for all objects, in every bucket the store uses. Every store needs one of its own, and none may be inside that of another store | none |
| `S3_REGION` | Region of the bucket, `AWS_REGION` works too | required for AWS |
| `S3_ENDPOINT` | URL of a service that is compatible with S3 | AWS |
| `S3_PATH_STYLE` | `true` puts the bucket into the path instead of the host name | `true` with `S3_ENDPOINT`, otherwise `false` |
| `METADATA_STORE` | `sqlite`, `postgres`, `sqlserver` or `mysql` | `sqlite` |
| `METADATA_CONNECTION` | Connection string of the database server. It is never logged | required except for `sqlite` |

Credentials for S3 come from the usual places of the AWS SDK, for example `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY` or the role of the machine.

## One Domain for Everything

With `GATEWAY_URL=https://storage.example.com`, port 10006 serves everything. A proxy or tunnel with the certificate only needs this one port, and `storage.example.com` shows the web page.

- **By host name**, the default: every service has a name such as `<account>.blob.core.storage.example.com`. Clients connect with `EndpointSuffix=core.storage.example.com`.
- **By path**, with `GATEWAY_ROUTING=path`: `storage.example.com` is the only name. Blobs are at the root, queues at `/_queue`, tables at `/_table`. The *Connection* page shows the connection strings, with one of their own for file shares and for .NET.

The [README on GitHub](https://github.com/tieuanhquoc/FileBlobEmulator#one-domain-for-everything) has the details, examples for Caddy and nginx, and tells what a proxy must not change. Use an account key of your own, the one from the quick start is public.

## What Is Supported

| Service | Supported |
|---------|-----------|
| Blob | Block, append and page blobs, ranges, conditions, metadata, index tags, snapshots, leases, copy, incremental copy, tiers, batch, public containers, CORS, stored access policies, [versions, soft delete, legal hold, retention and expiry](https://github.com/tieuanhquoc/FileBlobEmulator#protecting-blobs), [static website](https://github.com/tieuanhquoc/FileBlobEmulator#static-website) |
| Data Lake Gen2 | Directories, append and flush, renaming files and directories, access control lists, on the port of the blob service and with the same data. See [limits](https://github.com/tieuanhquoc/FileBlobEmulator#file-shares-and-data-lake) |
| File | Shares, directories, files, ranges, snapshots, leases, copy, renaming, SMB properties and permissions, stored access policies. Only the REST API, see [limits](https://github.com/tieuanhquoc/FileBlobEmulator#file-shares-and-data-lake) |
| Queue | Queues, messages, visibility timeouts, time to live, stored access policies |
| Table | Tables, entities, `$filter`, `$select`, `$top`, continuation, entity group transactions, stored access policies |

| Connection | Notes |
|------------|-------|
| Connection string or account key | Signature is checked (SharedKey and SharedKeyLite) |
| Account SAS, service SAS, user delegation SAS | Signature, permissions, times and protocol are checked. The IP range `sip` is not |
| Entra ID token | Needs HTTPS, and `ENTRA_TOKENS=true` when there is a gateway. Only lifetime, issuer and audience are checked, **not the signature**, so any token of that form gets full access. That is why they are also refused by default as soon as there is a user, an app or a second store |
| No credentials | Refused, except for reading containers with public access |

Tried on 2026-12-25 against the Docker image with content on disk and SQLite, using [tests/clients](https://github.com/tieuanhquoc/FileBlobEmulator/tree/master/tests/clients):

| Client | Versions (blobs, queues, tables, file shares, Data Lake) |
|--------|----------|
| .NET | 12.30.2, 12.28.2, 12.13.0, 12.28.1, 12.28.1 |
| Python | 12.31.1, 12.18.2, 12.7.0, 12.27.1, 12.26.1 |
| JavaScript | 12.34.0, 12.32.0, 13.3.2, 12.33.0, 12.31.0 |
| Go | 1.8.4, 1.0.1, 1.4.2, 1.7.2, 1.7.1 |
| Azure CLI | 2.82.0 |

**Not supported:** mounting shares (SMB, NFS, SFTP), encryption with customer keys and scopes, copying from another server or from a file share to a blob, queries inside blobs, object replication, change feed, and SAS that is limited to one user, an encryption scope, or certain headers or query parameters. An option the server does not know is refused instead of being ignored.

## Persistent Storage

Mount a volume at `/app/blob-data`. Without one, the data is gone when the container is removed. Use one container per volume.

With `CONTENT_STORE=s3` and a database server the container keeps nothing itself and needs no volume. Only a [migration in the web page](#migrate-from-azure-azurite-or-s3) of several runs needs one, because it remembers there what was copied. The bucket shows the same containers and folders as the store, for example `emulator/invoices/2026/january.pdf~<id>`. Files that were uploaded in parts are several objects in a folder `~parts`. A folder that is created in the web page appears in the bucket at once.

To keep a container in a bucket of its own, type the name of an existing bucket when you create the container in the web page, or later in its *Details*. Only new files go there.

Before you use S3:

- **Never rename, move or delete objects in S3.** The database knows them by their names.
- **No lifecycle rule of the bucket may delete or archive objects**, except `AbortIncompleteMultipartUpload`.
- Every store needs its own database and its own `S3_PREFIX`. Never run a copy of the database with the prefix of the original, and never put one prefix inside another.
- S3 together with SQLite still needs the volume. Without the SQLite file the names of all blobs are lost.
- SQL Server needs `ALTER DATABASE <name> SET ALLOW_SNAPSHOT_ISOLATION ON` once. MariaDB is not supported.

`docker exec storage dotnet FileBlobEmulator.dll verify` compares metadata and content and changes nothing. The [README on GitHub](https://github.com/tieuanhquoc/FileBlobEmulator#s3-and-database-servers) has the details.

## Backup and Restore

The commands `backup`, `check-backup` and `restore` use the same settings as the server. A backup can run while the server is running, and later ones only copy what is new.

Put the settings of the server in a file, so that both commands use the same. For the container from the quick start, `storage.env` has two lines, and every other setting it uses, such as `CONTENT_STORE`, belongs there too:

```
BLOB_ACCOUNT_NAME=devstoreaccount1
BLOB_ACCOUNT_KEY=<account key>
```

```bash
docker run --rm --volumes-from storage --env-file storage.env -v /path/on/another/disk:/backup \
  ghcr.io/tieuanhquoc/fileblobemulator:latest backup /backup
```

To restore, stop the server and fill an empty volume, then start the server on that one:

```bash
docker run --rm --env-file storage.env -v storage-restored:/app/blob-data -v /path/on/another/disk:/backup \
  ghcr.io/tieuanhquoc/fileblobemulator:latest restore /backup
```

Users, roles and the keys of apps are part of a backup. The keys only work with the same account key as before.

The restored store can be of another kind, for example S3 and PostgreSQL instead of a volume. The [README on GitHub](https://github.com/tieuanhquoc/FileBlobEmulator#backup-and-restore) has the details.

## Migrate from Azure, Azurite or S3

*Migrate* in the web page copies a storage account or S3 buckets to this server. The source is only read. *Check first* counts everything and names what cannot be copied, then you choose which container and folder each one goes to. The copy goes on when the page is closed. Run it again before your applications switch, to copy what has changed. For that, `/app/blob-data` has to be kept in between, also with S3 and a database server.

- **The server connects to the address that is typed there.** So whoever has the account key, and every server admin, can make it reach other machines of its network. Set `UI_MIGRATION=off` when you do not need it, above all when the page can be reached from the internet.
- In a container, `localhost` is the container itself. Use the IP address of the computer.

The same tool works without the page:

```bash
export MIGRATION_SOURCE="<connection string, URL with a SAS, or s3://bucket>"
export MIGRATION_TARGET="<connection string of FileBlobEmulator>"
docker run --rm -e MIGRATION_SOURCE -e MIGRATION_TARGET -v "$PWD":/work -w /work \
  --entrypoint migrate ghcr.io/tieuanhquoc/fileblobemulator:latest --dry-run
docker run --rm -e MIGRATION_SOURCE -e MIGRATION_TARGET -v "$PWD":/work -w /work \
  --entrypoint migrate ghcr.io/tieuanhquoc/fileblobemulator:latest
```

The first command only counts and names what cannot be copied. In a container, `localhost` is the container itself, so both connection strings need addresses that can be reached from there. For the target, use the addresses of the services with their own ports, such as `http://<host>:10000/<account>`, and not the gateway with `GATEWAY_ROUTING=path`: the tool was not tried through it. Run the second one again to copy what has changed since. The [README on GitHub](https://github.com/tieuanhquoc/FileBlobEmulator#migrate-from-azure-azurite-or-s3) lists what is copied and what is not.

## Upgrading from Earlier Versions

The first start of a version with file shares and Data Lake changes the database. **Earlier versions cannot open the store after that**, so back up the volume first. Versions without the command `backup` need a copy of the volume while the container is stopped.

The version with readable names in S3 changes the database once more, also for stores on disk. Objects that exist already keep their names under `chunks/` and stay readable. To give them the new names, make a backup and restore it into an empty store. With millions of objects in S3, the first start can take minutes, and the ports open only after it. An interrupted upgrade starts over at the next start.

The version with [stores, users and permissions](#stores-users-and-permissions) changes the database again, with every kind of storage. Nothing is moved, and existing connection strings, SAS links and names stay the same. As before, earlier versions cannot open the store after that, so make a backup first, **with the version that you use now**. The new one only makes backups of stores that it has upgraded, but it can restore a backup of the version before. A database that also has tables of another program with the names `stores`, `users`, `access_keys` or `permissions` is refused, and the version before can still open it.

Options that earlier versions ignored are refused now, for example an encryption scope. A client that sends one gets the error `UnsupportedHeader` with the name of the option.

Access is checked more strictly than before:

- A SAS that writes, lists or copies index tags needs the permission for tags (`t`), like in Azure. Public access never shows tags.
- A blob in the container `$root` can be reached through its short address only with a SAS for `$root`. Before, a SAS for a container with the same name as the blob opened it.
- Parameters such as `rsct`, which change the headers of a download, only work in a service SAS or user delegation SAS, where they are signed.

### From the Version without a Database

The data format changed. The server does not start on a `blob-data` directory of the version that stored one file per blob, and leaves it untouched. Use an empty directory, and keep the old version if you still need that data.

Requests without credentials worked in earlier versions. They are refused now.

Port 8080 of earlier images still serves blobs.

## Source Code

GitHub: [github.com/tieuanhquoc/FileBlobEmulator](https://github.com/tieuanhquoc/FileBlobEmulator)

## License

Apache License 2.0
