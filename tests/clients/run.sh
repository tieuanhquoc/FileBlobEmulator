#!/usr/bin/env bash
# Lets real Azure SDKs and the Azure CLI use a running server. See README.md in this directory.
set -uo pipefail
cd "$(dirname "$0")" || exit 1

# The well-known account of the Azurite documentation, on the default ports.
key="Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw=="
host="http://127.0.0.1"
account="devstoreaccount1"
export STORAGE_CONNECTION="${STORAGE_CONNECTION:-DefaultEndpointsProtocol=http;AccountName=$account;AccountKey=$key;BlobEndpoint=$host:10000/$account;QueueEndpoint=$host:10001/$account;TableEndpoint=$host:10002/$account;FileEndpoint=$host:10004/$account;}"

dotnet_client() { (cd dotnet && dotnet run client.cs); }
python_client() { (cd python && { [ -d .venv ] || python3 -m venv .venv; } && .venv/bin/pip install -q --disable-pip-version-check -r requirements.txt && .venv/bin/python client.py); }
node_client() { (cd node && corepack pnpm install --frozen-lockfile --silent && node client.js); }
go_client() { (cd go && go run .); }
cli_client() { bash azure-cli/client.sh; }

failed=0
check() {
    echo "$1"
    if ! command -v "$2" > /dev/null; then
        echo "  skipped, $2 is not installed"
    elif ! "$3"; then
        echo "  FAILED"
        failed=1
    fi
}

check ".NET" dotnet dotnet_client
check "Python" python3 python_client
check "Node.js" corepack node_client
check "Go" go go_client
check "Azure CLI" az cli_client
exit $failed
