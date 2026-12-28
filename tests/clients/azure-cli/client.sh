#!/usr/bin/env bash
set -euo pipefail

export AZURE_STORAGE_CONNECTION_STRING="$STORAGE_CONNECTION" AZURE_CORE_ONLY_SHOW_ERRORS=true
# Settings and sign-ins of the person who runs this are neither used nor changed.
AZURE_CONFIG_DIR="$(mktemp -d)"
export AZURE_CONFIG_DIR
trap 'rm -rf "$AZURE_CONFIG_DIR"' EXIT
run="$(date +%s)"

check() {
    if [ "$2" != "$3" ]; then
        echo "WRONG: $1: $2" >&2
        exit 1
    fi
    echo "  ok $1"
}

name="thư mục/Hóa đơn #1 100%.txt"
file="$AZURE_CONFIG_DIR/file"
printf 'xin chào' > "$file"
az storage container create --name "cli-$run" --output none
az storage blob upload --container-name "cli-$run" --name "$name" --file "$file" --metadata CreatedBy=cli --no-progress --output none
az storage blob download --container-name "cli-$run" --name "$name" --file "$file.back" --no-progress --output none
check "blob content" "$(cat "$file.back")" "xin chào"
check "metadata" "$(az storage blob metadata show --container-name "cli-$run" --name "$name" --query CreatedBy --output tsv)" "cli"
check "list by prefix" "$(az storage blob list --container-name "cli-$run" --prefix "thư mục/" --query '[].name' --output tsv)" "$name"
az storage container delete --name "cli-$run" --output none

az storage queue create --name "cli-$run" --output none
az storage message put --queue-name "cli-$run" --content "tin nhắn 1" --output none
check "queue message" "$(az storage message get --queue-name "cli-$run" --query '[0].content' --output tsv)" "tin nhắn 1"
az storage queue delete --name "cli-$run" --output none

az storage table create --name "cli$run" --output none
az storage entity insert --table-name "cli$run" --entity PartitionKey=VN RowKey=1 Total=3 Total@odata.type=Edm.Double --output none
check "table query" "$(az storage entity query --table-name "cli$run" --filter "PartitionKey eq 'VN' and Total gt 2.5" --query 'items[].Total' --output tsv)" "3.0"
az storage table delete --name "cli$run" --output none

# Behind a gateway that goes by the path, file shares have a connection string of their own.
export AZURE_STORAGE_CONNECTION_STRING="${STORAGE_FILE_CONNECTION:-$STORAGE_CONNECTION}"
az storage share create --name "cli-$run" --output none
az storage directory create --share-name "cli-$run" --name "thư mục" --output none
az storage file upload --share-name "cli-$run" --path "$name" --source "$file" --no-progress --output none
az storage file download --share-name "cli-$run" --path "$name" --dest "$file.share" --no-progress --output none
check "file share content" "$(cat "$file.share")" "xin chào"
check "file share list" "$(az storage file list --share-name "cli-$run" --path "thư mục" --query '[].name' --output tsv)" "${name#*/}"
az storage share delete --name "cli-$run" --output none

export AZURE_STORAGE_CONNECTION_STRING="$STORAGE_CONNECTION"

# Data Lake is served by the port for blobs, and these commands take its address only as an option.
lake() { env -u AZURE_STORAGE_CONNECTION_STRING az storage fs "$@" --account-name "$(part AccountName)" --account-key "$(part AccountKey)" --blob-endpoint "$(part BlobEndpoint | sed "s/[.]blob[.]/.dfs./")"; }
part() { printf '%s' "$STORAGE_CONNECTION" | tr ';' '\n' | sed -n "s/^$1=//p"; }
lake create --name "cli-lake-$run" --output none
lake file upload --file-system "cli-lake-$run" --path "$name" --source "$file" --output none
lake directory move --file-system "cli-lake-$run" --name "thư mục" --new-directory "cli-lake-$run/moved" --output none
check "Data Lake directory is renamed" "$(lake file list --file-system "cli-lake-$run" --query '[].name' --output tsv | tail -1)" "moved/${name#*/}"
lake delete --name "cli-lake-$run" --yes --output none

# Last one in run.sh, so it also removes the container that the clients share.
writers="$(az storage blob list --container-name clients-shared --query '[].name' --output tsv 2>/dev/null || true)"
for blob in $writers; do
    az storage blob download --container-name clients-shared --name "$blob" --file "$file.back" --no-progress --output none
    writer="${blob#from-}"
    check "reads what was written by ${writer%.txt}" "$(cat "$file.back")" "${writer%.txt}: xin chào"
done
az storage container delete --name clients-shared --output none
