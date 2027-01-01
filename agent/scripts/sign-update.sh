#!/usr/bin/env bash
# Signs one agent build for the self-update (agent/src/update.rs): an ed25519 signature over
# "vrcxd-agent-update\n<version>\n<platform>\n<sha256 of the file>\n", the statement the agent
# checks, written base64 to <file>.sig where the server (AgentUpdates) reads it. With the public
# key given, it also checks the signature with it, so a secret and a variable that do not belong
# together fail the release instead of every agent refusing it. Needs OpenSSL 3.
#
#   agent/scripts/sign-update.sh <version> <platform> <file> <private-key.pem> [<public key, base64>]
set -euo pipefail

if [ $# -lt 4 ]; then
  echo "usage: $0 <version> <platform> <file> <private-key.pem> [<public key, base64>]" >&2
  exit 2
fi
version="$1" platform="$2" file="$3" key="$4" public="${5:-}"

dir="$(mktemp -d)"
trap 'rm -rf "$dir"' EXIT

sha256="$(openssl dgst -sha256 -r "$file" | cut -d' ' -f1)"
printf 'vrcxd-agent-update\n%s\n%s\n%s\n' "$version" "$platform" "$sha256" > "$dir/statement"
openssl pkeyutl -sign -inkey "$key" -rawin -in "$dir/statement" -out "$dir/signature"
base64 < "$dir/signature" | tr -d '\n' > "$file.sig"
echo "signed $file ($platform $version, sha256 $sha256)"

if [ -n "$public" ]; then
  # An ed25519 SubjectPublicKeyInfo is this 12-byte header and the raw key.
  { printf '\x30\x2a\x30\x05\x06\x03\x2b\x65\x70\x03\x21\x00'; printf '%s' "$public" | base64 -d; } > "$dir/public.der"
  openssl pkeyutl -verify -pubin -keyform DER -inkey "$dir/public.der" -rawin -in "$dir/statement" -sigfile "$dir/signature" >/dev/null \
    || { echo "the signature does not verify with the public key: AGENT_SIGNING_KEY and AGENT_UPDATE_PUBLIC_KEY are not a pair" >&2; exit 1; }
  echo "verified with the public key"
fi
