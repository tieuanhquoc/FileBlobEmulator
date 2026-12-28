import os
import urllib.error
import urllib.request
import uuid
from datetime import datetime, timedelta, timezone

from azure.data.tables import EdmType, EntityProperty, TableServiceClient
from azure.storage.blob import BlobSasPermissions, BlobServiceClient, generate_blob_sas
from azure.storage.filedatalake import DataLakeServiceClient
from azure.storage.fileshare import ShareClient
from azure.storage.queue import QueueClient

connection = os.environ["STORAGE_CONNECTION"]
run = uuid.uuid4().hex[:8]


def check(what, is_right):
    if not is_right:
        raise SystemExit(f"WRONG: {what}")
    print(f"  ok {what}")


service = BlobServiceClient.from_connection_string(connection, max_single_put_size=4 << 20, max_block_size=4 << 20)
container = service.create_container(f"python-{run}")
blob = container.get_blob_client("thư mục/Hóa đơn #1 100%.txt")
blob.upload_blob("xin chào", metadata={"CreatedBy": "python"})
check("blob content", blob.download_blob().readall().decode() == "xin chào")
check("metadata", blob.get_blob_properties().metadata == {"CreatedBy": "python"})
check("list by prefix", [item.name for item in container.list_blobs(name_starts_with="thư mục/")] == [blob.blob_name])

large = os.urandom(20 * 1024 * 1024 + 7)
container.upload_blob("large.bin", large, max_concurrency=4)
check("20 MB in blocks", container.download_blob("large.bin").readall() == large)

sas = generate_blob_sas(
    service.account_name, container.container_name, blob.blob_name, account_key=service.credential.account_key,
    permission=BlobSasPermissions(read=True), expiry=datetime.now(timezone.utc) + timedelta(hours=1))
link = f"{blob.url}?{sas}"
check("SAS link reads", urllib.request.urlopen(link).read().decode() == "xin chào")
try:
    status = urllib.request.urlopen(urllib.request.Request(link, method="DELETE")).status
except urllib.error.HTTPError as error:
    status = error.code
check("SAS link cannot delete", status == 403)
container.delete_container()

queue = QueueClient.from_connection_string(connection, f"python-{run}")
queue.create_queue()
queue.send_message("tin nhắn <1>")
message = queue.receive_message()
check("queue message", message.content == "tin nhắn <1>")
queue.delete_message(message)
check("queue is empty", queue.get_queue_properties().approximate_message_count == 0)
queue.delete_queue()

tables = TableServiceClient.from_connection_string(connection)
table = tables.create_table(f"python{run}")
big = 9007199254740993
table.upsert_entity({"PartitionKey": "VN", "RowKey": "it's 1", "Total": 3.0, "Big": EntityProperty(big, EdmType.INT64), "Paid": True})
found = list(table.query_entities("PartitionKey eq 'VN' and Big gt 9007199254740992L"))
check("table query and types", len(found) == 1 and isinstance(found[0]["Total"], float) and found[0]["Big"].value == big and found[0]["Paid"] is True)
tables.delete_table(f"python{run}")

# Behind a gateway that goes by the path, file shares have a connection string of their own.
share = ShareClient.from_connection_string(os.environ.get("STORAGE_FILE_CONNECTION", connection), f"python-{run}")
share.create_share()
directory = share.create_directory("thư mục")
file = directory.upload_file("Hóa đơn #1 100%.txt", large, max_concurrency=4)
check("20 MB in a file share", file.download_file().readall() == large)
file.rename_file("moved.txt")
check("file share is listed after a rename", [item.name for item in share.list_directories_and_files()] == ["thư mục", "moved.txt"])
share.delete_share()

# A connection string without an address for Data Lake would lead to Azure. It is served by the port for blobs.
# In a name like those of Azure, this SDK finds the account only behind the host of Data Lake.
# Where it is in neither the name nor the path, only the credential can say it.
lakes = DataLakeServiceClient(
    service.url.replace(".blob.", ".dfs."), credential={"account_name": service.credential.account_name, "account_key": service.credential.account_key})
lake = lakes.create_file_system(f"python-lake-{run}")
lake.get_file_client("thư mục/Hóa đơn #1 100%.txt").upload_data(large, overwrite=True, chunk_size=4 << 20)
lake.get_directory_client("thư mục").rename_directory(f"{lake.file_system_name}/moved")
paths = [item.name for item in lake.get_paths()]
check("Data Lake directory is renamed", paths == ["moved", "moved/Hóa đơn #1 100%.txt"])
check("Data Lake file is a blob", service.get_blob_client(lake.file_system_name, paths[1]).download_blob().readall() == large)
lake.delete_file_system()

shared = service.get_container_client("clients-shared")
if not shared.exists():
    shared.create_container()
shared.upload_blob("from-python.txt", "python: xin chào", overwrite=True)
writers = []
for name in shared.list_blob_names():
    writer = name.removeprefix("from-").removesuffix(".txt")
    if shared.download_blob(name).readall().decode() != f"{writer}: xin chào":
        raise SystemExit(f"WRONG: {name}")
    writers.append(writer)
print("  ok reads what was written by " + ", ".join(writers))
