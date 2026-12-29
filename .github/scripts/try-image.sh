#!/bin/bash
# Starts an image, stores a blob and reads it again after a restart. Usage: try-image.sh <image> [options of docker run]
#
# With "--security-opt seccomp=.github/scripts/old-docker-seccomp.json" the system calls that Linux got after 4.5 are
# refused, like by Docker on CentOS 7. Its libseccomp does not know them, and Docker answers with "not permitted" instead
# of "not there", so the C library does not fall back to an older call. That broke every write of a file on Alpine.
# statx is missing in the list, because newer versions of Docker need it themselves to start a container.
set -euo pipefail
image="$1"
options=("${@:2}")
name="try-image-$$"
trap 'docker rm -fv "$name" > /dev/null 2>&1 || true' EXIT

# The public key of the storage emulator.
key='Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw=='
docker run -d --name "$name" -p 127.0.0.1::10000 -p 127.0.0.1::10003 \
  -e BLOB_ACCOUNT_NAME=devstoreaccount1 -e BLOB_ACCOUNT_KEY="$key" ${options[@]+"${options[@]}"} "$image" > /dev/null

# The health check of the image itself.
wait_until_healthy() {
  for _ in $(seq 60); do
    [ "$(docker inspect -f '{{.State.Health.Status}}' "$name")" = healthy ] && return
    sleep 1
  done
  docker logs "$name"
  echo "The image did not become healthy." >&2
  exit 1
}

# send <method> <path> <content type> <x-ms headers, sorted> <body>: a request signed with the account key.
send() {
  local date length string signature
  date="$(LC_ALL=C TZ=GMT date '+%a, %d %b %Y %H:%M:%S GMT')"
  length="${#5}"
  [ "$length" = 0 ] && length=''
  string="$(printf '%s\n\n\n%s\n\n%s\n\n\n\n\n\n\n%sx-ms-date:%s\nx-ms-version:2021-12-02\n/devstoreaccount1/devstoreaccount1%s' \
    "$1" "$length" "$3" "$4" "$date" "${2/\?restype=container/$'\n'restype:container}")"
  signature="$(printf '%s' "$string" | openssl dgst -sha256 -mac HMAC -macopt "hexkey:$(printf '%s' "$key" | base64 -d | od -An -tx1 | tr -d ' \n')" -binary | base64)"
  local headers=(-H "x-ms-date: $date" -H 'x-ms-version: 2021-12-02' -H "Content-Type: $3" -H "Authorization: SharedKey devstoreaccount1:$signature")
  [ -z "$4" ] || headers+=(-H "${4%$'\n'}")
  [ "$1" = GET ] || headers+=(--data-binary "$5")
  curl -sS --fail-with-body -X "$1" "${headers[@]}" "http://$(docker port "$name" 10000)/devstoreaccount1$2"
}

wait_until_healthy
send PUT '/try?restype=container' text/plain '' ''
send PUT /try/hello.txt text/plain $'x-ms-blob-type:BlockBlob\n' hello
docker stop -t 60 "$name" > /dev/null
[ "$(docker inspect -f '{{.State.ExitCode}}' "$name")" = 0 ] || { docker logs "$name"; echo "The server did not stop cleanly." >&2; exit 1; }
docker start "$name" > /dev/null
wait_until_healthy
[ "$(send GET /try/hello.txt text/plain '' '')" = hello ] || { echo "The blob is not there any more." >&2; exit 1; }
curl -sS --fail "http://$(docker port "$name" 10003)/" | grep -q '<script' || { echo "The web page is missing." >&2; exit 1; }
help="$(docker run --rm ${options[@]+"${options[@]}"} --entrypoint migrate "$image" --help || true)"
[[ "$help" == *MIGRATION_SOURCE* ]] || { echo "The migration tool does not start." >&2; exit 1; }
# In the network of the server, "127.0.0.1" is the server. The copy goes to the same store, under another name.
connection="DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=$key;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1"
docker run --rm ${options[@]+"${options[@]}"} --network "container:$name" -w /tmp -e MIGRATION_SOURCE="$connection" -e MIGRATION_TARGET="$connection" \
  --entrypoint migrate "$image" --include try --container copied
[ "$(send GET /copied/hello.txt text/plain '' '')" = hello ] || { echo "The migration tool did not copy the blob." >&2; exit 1; }
# The same through the web page, which starts the tool inside of the server.
page="http://$(docker port "$name" 10003)"
cookies="$(mktemp)"
ask() { curl -sS --fail-with-body -b "$cookies" -c "$cookies" -H "Origin: $page" -H 'Content-Type: application/json' "$page/api/$1" "${@:2}"; }
ask session -d "{\"key\":\"$key\"}" > /dev/null
ask migration -d "{\"source\":\"$connection\",\"items\":[{\"kind\":\"container\",\"name\":\"try\",\"to\":\"paged/in/here\"}]}" > /dev/null
for _ in $(seq 60); do
  state="$(ask migration)"
  [[ "$state" == *'"state":"running"'* ]] || break
  sleep 1
done
rm -f "$cookies"
[ "$(send GET /paged/in/here/hello.txt text/plain '' '')" = hello ] || { echo "The web page did not copy the blob: $state" >&2; exit 1; }
for command in 'backup /tmp/backup' 'check-backup /tmp/backup' verify; do
  # shellcheck disable=SC2086 # Command and argument.
  docker exec "$name" dotnet FileBlobEmulator.dll $command > /dev/null || { echo "'$command' failed." >&2; exit 1; }
done
echo "The image works."
