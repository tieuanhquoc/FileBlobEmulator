# FileBlobEmulator

[![License](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Vulnerabilities](https://sonarcloud.io/api/project_badges/measure?project=tieuanhquoc_FileBlobEmulator&metric=vulnerabilities)](https://sonarcloud.io/summary/new_code?id=tieuanhquoc_FileBlobEmulator)
[![CodeQL Advanced](https://github.com/tieuanhquoc/FileBlobEmulator/actions/workflows/codeql.yml/badge.svg)](https://github.com/tieuanhquoc/FileBlobEmulator/actions/workflows/codeql.yml)

An emulator for Azure Storage: blobs, Data Lake Gen2, file shares, queues and tables. It speaks the same protocol as Azurite and is built to not lose data:

- A write is confirmed only after content and metadata are stored, on disk or in S3 and a database server.
- Committed content is deleted only by the request that removes its last reference. No job looks for unused content.
- Only two things expire: blocks that were uploaded but never committed, 7 days after the last block of that blob as in Azure, and what you gave a time yourself, such as the days of soft delete.
- Files left over from a crash are moved to `quarantine/`, not deleted. In S3 they stay where they are and `verify` lists them.
- The server refuses to start when the metadata and the content do not belong together, or when another server uses them.

Content can be in files or in S3, and metadata in SQLite, PostgreSQL, SQL Server or MySQL.

It is meant for development and tests with one server. Do not expose it to the internet.

## Quick Start

### Run with Docker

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

### Run from Source

Needs the .NET 10 SDK, and Node 24 with corepack for the [web page](#web-page). Without the first two commands the server runs without the page. The account and the ports for this are in `src/services/FileBlobEmulator/Properties/launchSettings.json`. It uses [one port per service](#one-port-per-service).

```bash
corepack pnpm --dir src/web/storage-ui install
corepack pnpm --dir src/web/storage-ui build
dotnet run --project src/services/FileBlobEmulator
```

### Connect

```
DefaultEndpointsProtocol=http;AccountName=<name>;AccountKey=<key>;BlobEndpoint=http://<name>.blob.core.storage.localhost:10006;QueueEndpoint=http://<name>.queue.core.storage.localhost:10006;TableEndpoint=http://<name>.table.core.storage.localhost:10006;FileEndpoint=http://<name>.file.core.storage.localhost:10006;
```

This connection string works in all Azure SDKs and the Azure CLI. The *Connection* page of the web page shows it ready to copy, without the key. The address for Data Lake is `http://<name>.dfs.core.storage.localhost:10006`.

Names that end in `.localhost` lead to your own computer in every browser, on macOS and on most Linux systems. Where an application does not find them, for example on Windows or in another container, use the ports below.

**.NET** (`Azure.Storage.Blobs`)

```csharp
using Azure.Storage.Blobs;

var container = new BlobContainerClient("<connection string>", "mycontainer");
await container.CreateIfNotExistsAsync();
await container.GetBlobClient("myblob.txt").UploadAsync(BinaryData.FromString("Hello, World!"), overwrite: true);
```

**Python** (`azure-storage-blob`)

```python
from azure.storage.blob import ContainerClient

container = ContainerClient.from_connection_string("<connection string>", "mycontainer")
if not container.exists():
    container.create_container()
container.upload_blob("myblob.txt", "Hello, World!", overwrite=True)
```

**JavaScript** (`@azure/storage-blob`)

```js
import { ContainerClient } from "@azure/storage-blob";

const container = new ContainerClient("<connection string>", "mycontainer");
await container.createIfNotExists();
await container.getBlockBlobClient("myblob.txt").uploadData(Buffer.from("Hello, World!"));
```

The SDK for tables in JavaScript refuses plain HTTP unless it gets `{ allowInsecureConnection: true }`.

**File shares in .NET** (`Azure.Storage.Files.Shares`, or `Microsoft.Azure.Storage.File` for older applications)

```csharp
using Azure.Storage.Files.Shares;

var share = new ShareClient("<connection string>", "myshare");
await share.CreateIfNotExistsAsync();
var file = share.GetRootDirectoryClient().GetFileClient("myfile.txt");
var content = BinaryData.FromString("Hello, World!").ToStream();
await file.CreateAsync(content.Length);
await file.UploadAsync(content);
```

**Azure CLI**

```bash
export AZURE_STORAGE_CONNECTION_STRING="<connection string>"
az storage blob list --container-name mycontainer --output table
```

In Storage Explorer, choose *Storage account or service* with the connection string.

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

![Blobs of a container with the preview of a JSON file](docs/images/web-page-blobs.png)

Open <http://storage.localhost:10006>, or <http://localhost:10003> without a gateway, and sign in with the account key or a connection string. The page shows and changes containers, file shares, queues and tables. Files and folders can be uploaded, downloaded, previewed, renamed and moved, blobs also to another container. It edits metadata and tags of blobs, takes snapshots, makes SAS links, and shows messages and entities with their types. It can also [copy another storage service](#migrate-from-azure-azurite-or-s3) to this one.

- People can sign in with a name and a password instead, and then only see and do what [their role](#stores-users-and-permissions) allows.
- The key and the password are checked by the server and are not kept in the browser. Signing in ends when the server restarts, or after 12 hours without use.
- Whoever has the account key can do everything here. Use HTTPS when others can listen.
- A proxy in front of it has to pass on the `Host` header unchanged. Otherwise the server takes the requests for those of a foreign page and refuses them. See [One Domain](#one-domain-for-everything).
- Without a gateway, when Docker publishes the services under other ports, enter those on the *Connection* page. SAS links and copied addresses use them then.

<details>
<summary>A table in the dark theme</summary>

![Entities of a table in the dark theme](docs/images/web-page-table-dark.png)

</details>

## Stores, Users and Permissions

The account key opens everything. For more than one person, project or app, a server admin can add these in the web page under *Administration*:

- **Stores** keep data apart, like several storage accounts in Azure. Two stores can both have a container `invoices`. The store of `BLOB_ACCOUNT_NAME` is the main one and is always there.
- **Users** sign in to the web page with a name and a password. An admin chooses the first password, and the user has to change it.
- **Apps** have no password and only use keys.
- **Keys** go into connection strings. Each one opens one store, with the rights of its user or app, and can be deleted without affecting the others. Users can also make keys for their own apps. A key is shown only once.

A role is given for a whole store, or for one container, file share, queue or table, or for all names that begin the same, such as `project-a-*`:

| Role | Can |
|------|-----|
| Reader | List and read |
| Writer | Also add, change, rename and delete what is inside: files, folders, messages, entities |
| Manager | Also create and delete containers, file shares, queues and tables with these names, and change their public access, access policies, metadata and legal holds |
| Server admin | Everything in every store, stores and users, choosing buckets and *Migrate* |

Without a role there is no access. Lists only show what somebody can reach. When a role is changed, a key deleted, or a user turned off, that counts at once, also for people who are signed in, for uploads that are still on their way, and for SAS links that were made with it.

A new password ends the other sessions of that user. It does not end keys and SAS links. To end those too, delete the keys and remove the role, or turn the user off.

### Connecting an App

The name of the key takes the place of the account name, and the addresses name the store. This is the key `appweb` for the store `project2`:

```
DefaultEndpointsProtocol=http;AccountName=appweb;AccountKey=<key>;BlobEndpoint=http://127.0.0.1:10000/project2;QueueEndpoint=http://127.0.0.1:10001/project2;TableEndpoint=http://127.0.0.1:10002/project2;FileEndpoint=http://127.0.0.1:10004/project2;
```

The web page shows the complete string when it makes the key. With a [gateway](#one-domain-for-everything) it depends on the routing:

- **By host name:** the store is part of the name, such as `project2.blob.core.storage.example.com`. `EndpointSuffix` only works when the key has the name of the store, so use the string with all addresses.
- **By path:** every store has the same addresses, and the name of the key says which store is meant. For file shares it is `appweb-file`, as in the [table above](#with-a-single-name).

`AccountName=<store>` with the account key of the settings opens any store too.

### Limits

- Roles are for whole containers, not for folders in them.
- With `GATEWAY_ROUTING=path`, a container with public access can be read without a key only in the main store, because the address does not name the store.
- The [static website](#static-website) belongs to the main store.
- Settings of a service, such as CORS and soft delete, belong to a store and need the role Manager for all of it.
- Names of stores and keys have 3 to 24 lower-case letters and digits and start with a letter.
- A store can be deleted only when it is empty. To move data between stores, use *Migrate* with this server as the source.
- After several wrong passwords, the next try with that name has to wait, up to a minute. So somebody who knows a name can keep its owner from signing in. The server cannot tell the two apart, because behind a proxy everybody has the same address. Do not leave the web page open to the internet.
- There is no log of who did what, no quota and no sign-in through another service.

### Changing the Account Key

Keys of apps are stored encrypted with the account key, because the server needs them to check signatures. Passwords are stored as a hash.

To change the account key, set the new one as `BLOB_ACCOUNT_KEY` and the old one as `BLOB_ACCOUNT_KEY2`, and restart. From then on, the keys are encrypted with the new one, and `BLOB_ACCOUNT_KEY2` can go once no client uses the old key. SAS links that users made on the web page stop working then.

When the old key is lost, the data and the passwords stay usable, but the keys of apps have to be made again.

## Settings

All settings are environment variables.

| Variable | Description | Default |
|----------|-------------|---------|
| `BLOB_ACCOUNT_NAME` | Name of the main store, which is what Azure calls a storage account | required |
| `BLOB_ACCOUNT_KEY` | Base64-encoded account key. It opens [every store](#stores-users-and-permissions) with full access | required |
| `BLOB_ACCOUNT_KEY2` | Second key that is accepted too, for [changing the key](#changing-the-account-key) without an interruption | none |
| `BLOB_ROOT` | Data directory | `blob-data` (image: `/app/blob-data`) |
| `BLOB_PORTS` | Ports of the blob service, comma-separated | `10000` (image: `10000,8080`) |
| `QUEUE_PORTS` | Ports of the queue service | `10001` |
| `TABLE_PORTS` | Ports of the table service | `10002` |
| `FILE_PORTS` | Ports of the file share service | `10004` |
| `UI_PORT` | Port of the web page, `off` turns it off | `10003` |
| `UI_MIGRATION` | Lets the web page [copy another storage service](#migrate-from-azure-azurite-or-s3) to this one, `off` turns it off | `on` |
| `WEB_PORT` | Port of the [static website](#static-website), `off` turns it off | `10005` |
| `GATEWAY_URL` | Address under which one port serves everything, see [One Domain](#one-domain-for-everything) | none, the gateway is off |
| `GATEWAY_PORT` | Port of the gateway, needs `GATEWAY_URL` | `10006` |
| `GATEWAY_ROUTING` | `host` tells the services apart by the host name, `path` by the path, so that [a single name](#with-a-single-name) is enough | `host` |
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
| `S3_BUCKET` | Existing bucket, the server does not create one. Containers can [use another one](#how-objects-are-named) | required for `s3` |
| `S3_PREFIX` | Folder for all objects, in every bucket the store uses. Every store needs one of its own, and none may be inside that of another store | none |
| `S3_REGION` | Region of the bucket, `AWS_REGION` works too | required for AWS |
| `S3_ENDPOINT` | URL of a service that is compatible with S3 | AWS |
| `S3_PATH_STYLE` | `true` puts the bucket into the path instead of the host name | `true` with `S3_ENDPOINT`, otherwise `false` |
| `METADATA_STORE` | `sqlite`, `postgres`, `sqlserver` or `mysql` | `sqlite` |
| `METADATA_CONNECTION` | Connection string of the database server. It is never logged | required except for `sqlite` |

Credentials for S3 come from the usual places of the AWS SDK, for example `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY` or the role of the machine.

`GET /health` answers `ok` when the server is ready.

## One Domain for Everything

With `GATEWAY_URL=https://storage.example.com` the server opens one more port, 10006, that serves everything. A proxy or tunnel that has the certificate only needs to send requests there. There are two ways to tell the services apart:

| | By host name (`GATEWAY_ROUTING=host`) | By path (`GATEWAY_ROUTING=path`) |
|---|---|---|
| Names in DNS and in the certificate | One per service | **One** |
| Connection strings | One for everything | A second one for file shares, and one per service in .NET |
| [Static website](#static-website) | Yes | No |

### With a Name per Service

This is the default. The host name decides, as in Azure:

| Name | Leads to |
|------|----------|
| `storage.example.com` | Web page |
| `<account>.blob.core.storage.example.com` | Blobs |
| `<account>.dfs.core.storage.example.com` | Data Lake |
| `<account>.queue.core.storage.example.com` | Queues |
| `<account>.table.core.storage.example.com` | Tables |
| `<account>.file.core.storage.example.com` | File shares |
| `<account>.web.core.storage.example.com` | [Static website](#static-website) |

The names are built like those of Azure, so the short connection string works:

```
DefaultEndpointsProtocol=https;AccountName=<account>;AccountKey=<key>;EndpointSuffix=core.storage.example.com
```

A wildcard certificate covers only one level, so `*.storage.example.com` is not enough. The certificate has to list the names above. The proxy has to pass on the `Host` header unchanged, otherwise the gateway answers 404.

### With a Single Name

With `GATEWAY_ROUTING=path` as well, one name leads to everything:

| Address | Leads to |
|------|----------|
| `https://storage.example.com/_ui/` | Web page. A browser that opens `https://storage.example.com` is sent there |
| `https://storage.example.com` | Blobs and Data Lake |
| `https://storage.example.com/_queue` | Queues |
| `https://storage.example.com/_table` | Tables |
| `https://storage.example.com`, with the account name `<account>-file` | File shares |
| `https://storage.example.com/_health` | `ok` when the server is ready |

```
DefaultEndpointsProtocol=https;AccountName=<account>;AccountKey=<key>;BlobEndpoint=https://storage.example.com;QueueEndpoint=https://storage.example.com/_queue;TableEndpoint=https://storage.example.com/_table;
```

SDKs lose the path of an address in some places. There, the name of the account says which service is meant, always with the same key:

| For | Connection string |
|------|----------|
| File shares, in every language | `DefaultEndpointsProtocol=https;AccountName=<account>-file;AccountKey=<key>;FileEndpoint=https://storage.example.com;` |
| Queues in .NET | `DefaultEndpointsProtocol=https;AccountName=<account>-queue;AccountKey=<key>;QueueEndpoint=https://storage.example.com;` |
| Tables in .NET | `DefaultEndpointsProtocol=https;AccountName=<account>-table;AccountKey=<key>;TableEndpoint=https://storage.example.com;` |

The *Connection* page shows all of them. When one of the SDKs [below](#what-is-supported) sends a request for queues, tables or file shares that would reach a blob, the server refuses it and says which account name is needed. It can only do so for clients that say what they are. **A program that signs requests by itself is not recognized**, so check its addresses.

- **Path:** the proxy must not remove or change it, because it is part of the signature.
- **`Host` header:** the proxy may change it.
- **Old SDKs** (`Microsoft.Azure.Storage` 11 and before) do not say which service they are for. They need the account name `<account>-blob`, `-queue`, `-table` or `-file`, or a SAS for one service, and are refused otherwise. Only the package for file shares was tried.
- **IP address:** SDKs look for the account in the path when the address is an IP, so use the name, also in your own network. Without DNS, an entry in the `hosts` file does, or the [ports of the services](#one-port-per-service).
- **Data Lake with the Azure CLI** needs a SAS, `az storage fs ... --account-name <account> --blob-endpoint https://storage.example.com --sas-token <token>`. With the key, the CLI cannot find the name of the account in the address.
- **SAS for queues and tables in .NET:** make them with clients that use the strings above. A `QueueClient` or `TableClient` that is given an address with `/_queue` or `/_table` signs or asks for the wrong thing.
- **Stored web pages** open without scripts, because they have the same address as the web page of this server.

### The Proxy

- **HTTPS:** the server takes every request at this port for HTTPS when the address begins with `https`, unless the proxy sends `X-Forwarded-Proto: http`. Let only the proxy reach the port.
- **HTTP/2:** turn it off in the proxy. With it, browsers send header names in lower case, and metadata that is saved in the web page loses its capitals. With Caddy the capitals change either way, see below.
- **Account key:** the key from the quick start is public. Use one of your own, for example from `openssl rand -base64 64`.
- **Size:** the proxy must not limit or buffer uploads. Clients send up to several hundred MB in one request.
- **Entra ID tokens** are refused on all ports once there is a gateway or a user, because their signature is not checked and anyone could make one up. Only set `ENTRA_TOKENS=true` in a network where you trust everyone.
- The other ports stay open. Do not publish them when only the gateway should be reachable.

For Caddy with a single name:

```
storage.example.com {
    reverse_proxy 127.0.0.1:10006
}
```

For nginx, without `http2`:

```nginx
server {
    # listen, server_name and the certificate
    underscores_in_headers on;             # metadata such as my_key is dropped otherwise
    large_client_header_buffers 4 32k;     # long blob names with a SAS

    location / {
        proxy_pass http://127.0.0.1:10006;  # nothing after the port, or the path changes
        proxy_http_version 1.1;
        proxy_set_header Host $http_host;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_request_buffering off;
        proxy_buffering off;
        client_max_body_size 0;
    }
}
```

**Proxies written in Go**, such as Caddy, Traefik and cloudflared, change the capitals of metadata names: `mykey` is stored as `Mykey`. This was seen with the proxy of the Go library, not with these programs. It does not matter to clients that ignore capitals, like the SDK for .NET.

The gateway was tried on 2026-12-28 with the SDKs and the Azure CLI below, and with Python, JavaScript and the Azure CLI behind a small HTTPS proxy written for that. With a single name, the SDKs for .NET, Python, JavaScript and Go and the Azure CLI were tried the same day behind the same kind of proxy. The configurations for Caddy and nginx themselves were **not tried yet**.

The [quick start](#quick-start) uses the same on one computer, without a proxy. When the address has a port of its own, the SDK for .NET refuses `EndpointSuffix` and needs the address of every service.

## What Is Supported

| Service | Supported |
|---------|-----------|
| Blob | Block, append and page blobs, ranges, conditions, metadata, index tags, snapshots, leases, copy, incremental copy, tiers, batch, public containers, CORS, stored access policies, [versions, soft delete, legal hold, retention and expiry](#protecting-blobs), [static website](#static-website) |
| Data Lake Gen2 | Directories, append and flush, renaming files and directories, access control lists, on the port of the blob service and with the same data. See [limits](#file-shares-and-data-lake) |
| File | Shares, directories, files, ranges, snapshots, leases, copy, renaming, SMB properties and permissions, stored access policies. Only the REST API, see [limits](#file-shares-and-data-lake) |
| Queue | Queues, messages, visibility timeouts, time to live, stored access policies |
| Table | Tables, entities, `$filter`, `$select`, `$top`, continuation, entity group transactions, stored access policies |

| Connection | Notes |
|------------|-------|
| Connection string or account key | Signature is checked (SharedKey and SharedKeyLite) |
| Account SAS, service SAS, user delegation SAS | Signature, permissions, times and protocol are checked. The IP range `sip` is not |
| Entra ID token | Needs HTTPS, and `ENTRA_TOKENS=true` when there is a gateway. Only lifetime, issuer and audience are checked, **not the signature**, so any token of that form gets full access. That is why they are also refused by default as soon as there is a user, an app or a second store |
| No credentials | Refused, except for reading containers with public access |

Tried on 2026-12-25 against the Docker image with content on disk and SQLite, using [tests/clients](tests/clients):

| Client | Versions (blobs, queues, tables, file shares, Data Lake) |
|--------|----------|
| .NET | 12.30.2, 12.28.2, 12.13.0, 12.28.1, 12.28.1 |
| Python | 12.31.1, 12.18.2, 12.7.0, 12.27.1, 12.26.1 |
| JavaScript | 12.34.0, 12.32.0, 13.3.2, 12.33.0, 12.31.0 |
| Go | 1.8.4, 1.0.1, 1.4.2, 1.7.2, 1.7.1 |
| Azure CLI | 2.82.0 |

**Not supported:** mounting shares (SMB, NFS, SFTP), encryption with customer keys and scopes, copying from another server or from a file share to a blob, queries inside blobs, object replication, change feed, and SAS that is limited to one user, an encryption scope, or certain headers or query parameters. An option the server does not know is refused instead of being ignored.

## Protecting Blobs

All of this is off until you turn it on, and the server enforces it: a protected blob can't be changed or deleted, not even with the account key.

| Feature | How to turn it on |
|---------|-------------------|
| Soft delete of blobs | Service properties, as in Azure: `az storage blob service-properties delete-policy update --enable true --days-retained 7` |
| Soft delete of containers | `CONTAINER_RETENTION_DAYS` |
| Versions | `BLOB_VERSIONING=true` |
| Legal hold and retention date | For every blob, with the SDK. In Azure the container has to allow it first, here it does not |
| Expiry | For every blob, with the SDK for Data Lake |

- A legal hold can be taken off again, and so can a retention date that is not locked.
- With versions, a protected blob can still be overwritten, because the protected version is kept.
- Deleting a soft-deleted blob permanently is refused. It goes when its days are over.
- Turning soft delete off does not shorten the time of what is deleted already.

## Static Website

Files in the container `$web` of the main store are served to everyone on port 10005, or at `<account>.web.core.<domain>` of a [gateway with a name per service](#with-a-name-per-service), with an index document and an error page:

```bash
az storage blob service-properties update --static-website true --index-document index.html --404-document 404.html
az storage blob upload-batch --destination '$web' --source ./dist
```

- Turning it on creates the container. Its access level has no effect on the website.
- `/docs/` shows `docs/index.html`. `/docs` is a file name, and the 404 page when there is no such file.
- CORS rules and metadata do not apply to this port, and it answers only `GET` and `HEAD`.

## File Shares and Data Lake

**File shares** work through the REST API, which is what the SDKs and the Azure CLI use. There is no SMB or NFS, so a share can't be mounted as a drive. Attributes, times and permissions (SDDL) are stored and returned, and nobody is refused because of them. NFS shares, links and soft delete of shares are not supported.

**Data Lake** works on every container, and the same files can be used as blobs.

- Owner, permissions and access control lists are stored and returned. They do not limit anyone.
- Renaming a directory is one transaction over all names in it, so a very large one takes time. Nothing is moved when something in it is protected or leased.
- Listing deleted paths is refused.
- In the SDKs for JavaScript, renaming and moving do not work with addresses that have the account in the path, such as `http://127.0.0.1:10000/<name>`, because these SDKs lose that part. This goes for files in shares too.

## S3 and Database Servers

[compose.sample.yml](compose.sample.yml) runs the server with PostgreSQL and a bucket. Without files of its own, the container needs no volume, except for a [migration in the web page](#in-the-web-page) of several runs.

| Content | Metadata | Notes |
|---------|----------|-------|
| disk | sqlite | The default. One directory holds everything |
| disk | database server | Back up both together |
| s3 | database server | No local disk is needed |
| s3 | sqlite | Losing the SQLite file loses the names of all blobs, although their content is still in S3 |

The settings alone do not move an existing store. To move it, make a [backup](#backup-and-restore) and restore it with the new settings. Any combination can be restored into any other.

### How Objects Are Named

A bucket shows the same containers and folders as the store:

```
my-bucket/emulator/                                  S3_PREFIX
├── store.id                                         says which store this is, never delete it
├── invoices/                                        container
│   └── 2026/12/
│       ├── january.pdf~3f2a9c4e8b7d4f1a9e6c5b2d8a7f0e13
│       ├── video.mp4~parts/9b1e…                    one object per block
│       └── receipts/~c04d…                          folder that was created
└── _shares/team/plan.docx~parts/51c7…               file share
```

- A blob that was uploaded in one request is one object, and downloading it from S3 gives the file. Everything written in parts is several objects in a folder `~parts`: blobs that an SDK splits into blocks, append and page blobs, files of Data Lake and file shares. Read those through the server.
- The id at the end is new for every upload. An object is never changed, because snapshots, versions and copies may use the one from before.
- A folder that is created in the web page or through Data Lake appears in S3 at once, by a small object that is deleted together with it. All other folders appear while something is in them: those that only come from the names of blobs, that were made on the way to a file, that a tool uploaded as an empty blob, or that existed before version 1.2.
- The names are only there for people. The database knows which object belongs to which blob, so **renaming, moving or deleting objects in S3 loses content**. An object stays in its folder and bucket when its blob or folder is renamed, moved or copied, also to another container. Before you delete a bucket, make sure that nothing refers to it any more.
- Characters that S3 or its tools handle badly, such as `%` and `\`, become `_`, and very long names are cut.

**A bucket for a container:** in the web page, type the name of an existing bucket into *Bucket* when you create the container, or later in its *Details*. The server writes a test object there first and refuses a bucket that it cannot use. No restart is needed.

- All buckets use the same `S3_ENDPOINT`, credentials and `S3_PREFIX`.
- Only new content goes to the new bucket. What is there already stays where it is and can be read as before, so keep the old bucket until `verify` runs without it.
- Containers that an app creates use `S3_BUCKET` until you choose another one. File shares always use it.
- Changing `S3_BUCKET` works the same way: it decides about new content only.

### Rules for the Buckets

- **No lifecycle rule may delete or archive objects**, because the server cannot know that they are gone. The only useful rule is `AbortIncompleteMultipartUpload`, which removes uploads that a crash interrupted.
- The credentials need `s3:GetObject`, `s3:PutObject`, `s3:DeleteObject` and `s3:AbortMultipartUpload` for the objects and `s3:ListBucket` for the bucket, for every bucket that a container uses.
- A copy of the database must never run with the bucket and prefix of the original. Both would take the same objects for their own, and one would delete what the other still uses.
- Uploads are buffered in memory, up to 64 MB for small ones plus a quarter of the available memory (between 64 and 512 MB) for the rest. Further uploads wait.
- When S3 does not answer, requests fail with status 503 after 30 seconds, large uploads after about 3 minutes. An upload that failed changes nothing.

### Rules for the Database

- The database has to exist and to be empty. The server creates its tables at the first start.
- Tested with PostgreSQL 17, SQL Server 2022 and MySQL 8.4. MariaDB is refused.
- SQL Server needs `ALTER DATABASE <name> SET ALLOW_SNAPSHOT_ISOLATION ON` once. With a self-signed certificate, as in its Docker image, add `TrustServerCertificate=True` to the connection string.
- The server does not start on settings that can lose confirmed changes: `fsync=off` in PostgreSQL, `innodb_flush_log_at_trx_commit` other than 1 or a binary log without `sync_binlog=1` in MySQL, and `DELAYED_DURABILITY = FORCED` in SQL Server.
- Only one server can use a database. After a crash, the next start waits a few seconds to make sure that the old one is really gone.
- When a connection breaks during a commit, the server finds out whether the change was stored before it answers. If it cannot find out within a minute, the request fails with `OperationTimedOut` and the content is kept.

```
METADATA_STORE=postgres    METADATA_CONNECTION=Host=db;Database=storage;Username=storage;Password=<password>
METADATA_STORE=sqlserver   METADATA_CONNECTION=Server=db;Database=storage;User ID=storage;Password=<password>
METADATA_STORE=mysql       METADATA_CONNECTION=Server=db;Database=storage;User ID=storage;Password=<password>
```

### Check a Store

`verify` compares metadata and content. It only reads, and it can run while the server is running. Use the settings of the server:

```bash
dotnet run --project src/services/FileBlobEmulator -- verify
docker exec storage dotnet FileBlobEmulator.dll verify
```

It lists content that is missing or has the wrong length together with the blobs that use it, and ends with exit code 1 then. It also lists content older than a day that nothing refers to, which a crash during an upload can leave in S3. It does not delete anything.

## Data Directory

Used for content on disk and for SQLite.

| Path | Content |
|------|---------|
| `metadata.db` | SQLite database with everything except blob content |
| `chunks/` | Blob content in files that are never changed after they were written. Not used with S3 |
| `incoming/` | Uploads in progress. What a crash leaves here goes to `quarantine/` |
| `quarantine/` | Files that no blob refers to after a crash. Safe to delete once nothing is missing |
| `migrations/` | What the web page has [copied from other services](#migrate-from-azure-azurite-or-s3). Has to stay until the last run, [here is why](#in-the-web-page). Used with S3 and database servers too |

- Use one server per directory. A second one refuses to start.
- To back up, use the command [backup](#backup-and-restore), or stop the server and copy the whole directory. Copying only the database or only `chunks/` gives a directory the server refuses.
- Blob names do not appear as file names here, unlike [in S3](#how-objects-are-named).

## Backup and Restore

A backup holds everything of a store: blobs with snapshots, versions and soft-deleted ones, file shares, queues with their messages and tables, with the same ETags and times. The server can keep running meanwhile.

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

From source, it is `dotnet run --project src/services/FileBlobEmulator -- backup <directory>`.

| Command | What it does |
|---------|--------------|
| `backup <directory>` | Adds a snapshot to the directory. Only content that is not there yet is copied |
| `check-backup <directory> [name]` | Reads a snapshot, the newest one by default, and compares it with its checksums |
| `restore <directory> [name]` | Fills an **empty** store with a snapshot, then compares metadata and content |

- Exit code 0 means that everything is there. With 1, the output names what is missing or why nothing was done.
- Keep backups on another disk or computer. They are not encrypted. The account key and the settings are not part of them.
- A backup shows the store at one moment. When blobs are replaced all the time, it reads the metadata again until it has all content that belongs together, and gives up after 10 attempts.
- Every directory belongs to one store. A restored store is a new one and needs a new directory.
- The target of a restore can also be another empty directory, database or prefix of S3. A restore that is interrupted leaves the store empty, so run it again. In S3, content it had already uploaded stays behind, and `verify` lists it.
- Users, roles and the keys of apps are part of a backup. The keys only work after a restore when the server has the same account key as before, or has it as [`BLOB_ACCOUNT_KEY2`](#changing-the-account-key).
- In S3, a restored store has everything in its `S3_BUCKET`, with [readable names](#how-objects-are-named). Which container used which bucket is not part of a backup, so choose the buckets again.
- Soft-deleted data whose time is over by then is removed when the restored server starts.
- When `check-backup` names damaged content, delete the file with that name in `chunks/` of the backup and run `backup` again, which copies it anew as long as the store still has it. `backup` itself only compares lengths.
- To save space, delete the whole directory and make a new backup. A single directory in `snapshots/` can be deleted too, but its content in `chunks/` stays.

## Upgrading from Earlier Versions

The first start of a version with file shares and Data Lake adds tables and columns to the database. **Earlier versions cannot open the store after that**, so back it up first. Versions without the command `backup` need a copy of the whole [data directory](#data-directory), or of the database and the bucket, while the server is stopped.

The version with [readable names in S3](#how-objects-are-named) changes the database once more, also for stores on disk. Objects that exist already keep their names under `chunks/` and stay readable. To give them the new names, make a [backup](#backup-and-restore) and restore it into an empty store. With millions of objects in S3, the first start can take minutes, and the ports open only after it. An interrupted upgrade starts over at the next start.

The version with [stores, users and permissions](#stores-users-and-permissions) changes the database again, with every kind of storage. Nothing is moved, and existing connection strings, SAS links and names stay the same. As before, earlier versions cannot open the store after that, so make a backup first, **with the version that you use now**. The new one only makes backups of stores that it has upgraded, but it can restore a backup of the version before. A database that also has tables of another program with the names `stores`, `users`, `access_keys` or `permissions` is refused, and the version before can still open it.

Options that earlier versions ignored are refused now, for example an encryption scope. A client that sends one gets the error `UnsupportedHeader` with the name of the option.

Access is checked more strictly than before:

- A SAS that writes, lists or copies index tags needs the permission for tags (`t`), like in Azure. Public access never shows tags.
- A blob in the container `$root` can be reached through its short address only with a SAS for `$root`. Before, a SAS for a container with the same name as the blob opened it.
- Parameters such as `rsct`, which change the headers of a download, only work in a service SAS or user delegation SAS, where they are signed.

### From the Version without a Database

The data format changed. The server does not start on a `blob-data` directory of the version that stored one file per blob, and leaves it untouched. Use an empty directory, and keep the old version if you still need that data.

Requests without credentials worked in earlier versions. They are refused now.

## Migrate from Azure, Azurite or S3

The migration tool copies a storage account or S3 buckets to a running FileBlobEmulator. It reads every blob and file back and compares it. The source is only read.

### In the Web Page

*Migrate* in the web page copies from a connection string, a URL with a SAS, or S3:

1. **Check first** counts everything and names what cannot be copied. Nothing is written.
2. **Choose what goes where:** each container can go to any container and folder of this server, also to new ones. In a folder, the settings of the source container, such as its metadata and access policies, are left out. Queues, tables and file shares can get another name.
3. **Copy.** It goes on when the page is closed, and can be stopped and continued. Run it again before your applications switch, to copy what has changed.

- The keys of the source stay in the memory of the page and of the running copy. They are not stored, so the page asks for them again after it was reloaded.
- One copy runs at a time. It ends when the server stops. Start it again then, and only the rest is copied.
- What was copied is remembered in `BLOB_ROOT/migrations`, without keys. Keep it until your applications have switched, in a container on a volume. Without it, the next run reads and compares everything, and what has changed in the source since then is reported as different instead of copied.
- **The server connects to the address that is typed there.** So whoever has the account key, and every server admin, can make it reach other machines of its network. Addresses where clouds hand out credentials, such as `169.254.169.254`, are refused. Set `UI_MIGRATION=off` when you do not need it, above all when the page can be reached from the internet.
- **Addresses:** in a container, `localhost` is the container itself. Use the IP address of the computer. The Azure SDK loses the account in an address such as `http://azurite:20000/<account>`, so without an IP address the port has to be one from 10000 to 10004.
- For large blobs, there has to be free space for temporary files in the container.

### On the Command Line

```bash
export MIGRATION_SOURCE="<connection string, URL with a SAS, or s3://bucket>"
export MIGRATION_TARGET="<connection string of FileBlobEmulator>"
docker run --rm -e MIGRATION_SOURCE -e MIGRATION_TARGET -v "$PWD":/work -w /work \
  --entrypoint migrate ghcr.io/tieuanhquoc/fileblobemulator:latest --dry-run
docker run --rm -e MIGRATION_SOURCE -e MIGRATION_TARGET -v "$PWD":/work -w /work \
  --entrypoint migrate ghcr.io/tieuanhquoc/fileblobemulator:latest
```

The tool is in the image since version 1.2. From source, it is `dotnet run --project src/tools/StorageMigrator -- --dry-run`. In a container, `localhost` is the container itself, so both connection strings need addresses that can be reached from there. For the target, use the addresses of the services with their own ports, such as `http://<host>:10000/<account>`, and not the gateway with `GATEWAY_ROUTING=path`: the tool was not tried through it. For S3, pass the variables of AWS in the same way, for example `-e AWS_ACCESS_KEY_ID -e AWS_SECRET_ACCESS_KEY -e AWS_REGION -e AWS_ENDPOINT_URL_S3`.

`--dry-run` counts everything and names what cannot be copied. `--help` lists all options.

To move with only a short interruption, copy while the applications still use the source, stop them, run the same command again for what has changed, and give them the new connection string. The file `storage-migration.jsonl` in the current directory remembers what was copied, which is why the container gets that directory. It contains names, but no keys. `--container <name>/<folder>` copies a single container into a folder.

### What Is Copied

| Source | Copied | Not copied |
|--------|--------|------------|
| Azure, Azurite, FileBlobEmulator | Blobs, snapshots, tags, containers with access policies, tables, file shares with attributes and permissions, directories and access control lists of Data Lake, queues | Older versions, soft-deleted data, leases, uncommitted blocks, snapshots of shares, blobs in the archive tier, service settings such as CORS |
| S3 | Current objects with headers, metadata and tags | Older versions, access rules, lifecycle rules, objects in Glacier |

- What is not copied because of an error is listed as `NOT COPIED` and the rest continues. The exit code is 2 then.
- Content types, encodings, languages, dispositions and cache settings are copied as they are in the source. A file that was uploaded there without a type has `application/octet-stream` here too, so a browser downloads it instead of showing it.
- An empty folder that a tool keeps as an empty object with a `/` at the end of its name arrives as an empty folder.
- Data in the target that the tool did not write is compared, not replaced. That includes the headers named above. Versions up to 1.2.0 compared only the type of them. To compare what they took for a copy once more, run the command with a new `--journal` file. The same goes for metadata, access policies and access control lists of what is already there. `--overwrite`, or *Replace what is different here*, replaces them. What was deleted in the source is named and kept in the target.
- Applications can use the target during the copy. A blob or entity that somebody else writes at the same moment is kept and reported, and so is a snapshot that somebody takes of a copy. File shares have no way to check that in one step, so do not write to the same files during the copy.
- Until a blob of several steps or a file is complete, it has `storage_migrator` in its metadata. The next run goes on with it after an interruption, but only when everything in it comes from the source. Otherwise it is kept and reported.
- ETags, creation times of blobs and timestamps of entities are new.
- Messages stay in the source unless `--queue-messages` is given or *Copy messages in queues* is on. They have to be received to be read, which hides them for up to 10 minutes and raises their dequeue count. Stop the consumers before.
- Entities with `NaN` or infinite numbers cannot be written by the .NET client.
- **Azure:** reading costs egress fees, the dry run tells how many bytes it will be. A SAS needs the permissions to read, list and read tags (`rlt`), and for access control lists of Data Lake also `e`. A SAS cannot read access policies, and one for a single container not its metadata either. The tool reports that. For an account with a hierarchical namespace, add `--data-lake` if the tool says that it could not find out.
- **Azurite:** work on a copy. Stop Azurite, copy its whole data directory including the database, and start Azurite on the copy. Its garbage collection runs at startup and can delete content. Blobs it can no longer read are listed.
- **S3:** credentials and address come from the usual variables, such as `AWS_PROFILE` and `AWS_ENDPOINT_URL_S3`. Metadata like `my-key` becomes `my_key`, because Azure does not allow the hyphen. A bucket whose name is not valid for a container needs another name, with `--container` or in the web page. Changing only the tags of an object is not noticed by a later run.
- The tool was tested with this server, Azurite and SeaweedFS. It was **not yet tested with Azure itself or AWS**.

## Development

```bash
dotnet build FileBlobEmulator.sln
dotnet test --project tests/FileBlobEmulator.Tests
```

The tests start the real server on free ports with a temporary directory, use the Azure SDKs, and kill the server while it writes. To run the protocol tests against another server, for example Azurite, set `TEST_ENDPOINTS` to `blob-url,queue-url,table-url,file-url`.

`tests/clients/run.sh` lets the SDKs for .NET, Python, JavaScript and Go and the Azure CLI use a server that is already running, see its [README](tests/clients/README.md).

The tests of `tests/FileBlobEmulator.Tests` run against other stores too:

| Variable | Value |
|----------|-------|
| `TEST_METADATA` | `postgres`, `sqlserver` or `mysql` |
| `TEST_METADATA_CONNECTION` | Connection string of a user who may create databases. Every test gets a database of its own |
| `TEST_CONTENT` | `s3` |
| `TEST_S3_ENDPOINT` | URL of the S3 test service, where the tests create the buckets `fbe-test` and `fbe-test-2`. Credentials come from `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY`. With it, `pnpm test:e2e` tests choosing a bucket too |
| `TEST_LOG_DIR` | Directory for the output of every server the tests start, to look into a failure |

One run writes about 3 GB to S3. When the test service is full, servers do not start or answer 503.

The web page is in `src/web/storage-ui` (React, components of [Untitled UI](https://github.com/untitleduico/react)). Run these there, with the Node version of `.nvmrc`:

| Command | What it does |
|---------|--------------|
| `pnpm dev` | Serves the page with reloading, for a server on port 10003. `STORAGE_UI_SERVER` names another one |
| `pnpm test` | Fast tests without a browser |
| `pnpm build` | Checks types and builds into `dist/`. The next `dotnet build` copies it next to the server |
| `pnpm test:e2e` | Uses the page in the installed Chrome with a real server. Needs `pnpm build` and `dotnet build` before |

Every build runs the .NET, Meziantou and banned-API analyzers. Packages are set in `Directory.Build.props`, severities in `.editorconfig`, and APIs that can lose stored data in `BannedSymbols.txt`.

Logs go to the console and to `logs/blobserver-<date>.log` as JSON. Files are kept for 14 days.

### Publishing the Image

Every pull request builds the image for amd64 and arm64 and tries it, without publishing it. It is tried a second time with the system calls refused that Docker on older systems such as CentOS 7 refuses. A tag on `master` publishes it to `ghcr.io/tieuanhquoc/fileblobemulator`:

```bash
git tag v1.2.3 origin/master
git push origin v1.2.3
```

This makes the image tags `1.2.3` and `latest`. A version with a suffix, such as `v1.2.3-rc.1`, leaves `latest` as it is. Every version also has a tag for each processor, such as `1.2.3-amd64`.

## License

Apache License 2.0 - See [LICENSE](LICENSE) for details. The licences of what the web page contains are delivered with it as `/licenses.md` and `/notices.txt`.
