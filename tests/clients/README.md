# Clients

Small programs that use a running server the way an application does, with the Azure SDK of each language and with the Azure CLI.
The tests in `../FileBlobEmulator.Tests` go into far more detail, but only with the SDK for .NET.

Start the server as in the quick start of the main `README.md`, then:

```bash
tests/clients/run.sh
```

- `STORAGE_CONNECTION` names another server. The long form of the connection string is needed, because the SDK for Go does not know `UseDevelopmentStorage=true`.
- Every client makes a container, a queue, a table, a file share and a Data Lake file system with a new name and deletes them at the end. A client that fails leaves them behind.
- All clients also write to the container `clients-shared` and read what the others have written. The Azure CLI runs last and deletes it.
- A client whose tool is not installed is skipped.
