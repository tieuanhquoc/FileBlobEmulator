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

# Last one in run.sh, so it also removes the container that the clients share.
writers="$(az storage blob list --container-name clients-shared --query '[].name' --output tsv 2>/dev/null || true)"
for blob in $writers; do
    az storage blob download --container-name clients-shared --name "$blob" --file "$file.back" --no-progress --output none
    writer="${blob#from-}"
    check "reads what was written by ${writer%.txt}" "$(cat "$file.back")" "${writer%.txt}: xin chào"
done
az storage container delete --name clients-shared --output none
