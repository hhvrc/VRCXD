#!/usr/bin/env bash
# Makes the ed25519 key pair the agent's self-update is signed with (agent/src/update.rs), once.
# Prints the private key for the repository secret AGENT_SIGNING_KEY and the public key for the
# repository variable AGENT_UPDATE_PUBLIC_KEY; publish.yml signs every release's agent builds with
# the first and builds the second into the agents. Nothing is written to disk but a temporary
# folder that is removed again. Needs OpenSSL 3.
#
#   agent/scripts/update-key.sh
#
# A new key pair is a break: agents built with the old public key refuse builds signed with the new
# private key, so they have to be updated by hand once.
set -euo pipefail

dir="$(mktemp -d)"
trap 'rm -rf "$dir"' EXIT

openssl genpkey -algorithm ed25519 -out "$dir/key.pem" 2>/dev/null
# The raw 32-byte public key is the last 32 bytes of its DER form.
public="$(openssl pkey -in "$dir/key.pem" -pubout -outform DER | tail -c 32 | base64 | tr -d '\n')"

cat <<MSG
Repository secret AGENT_SIGNING_KEY (Settings, Secrets and variables, Actions, Secrets), all lines:

$(cat "$dir/key.pem")

Repository variable AGENT_UPDATE_PUBLIC_KEY (the Variables tab):

$public

Or with the GitHub CLI: save the private key above to a file outside the repository, then

  gh secret set AGENT_SIGNING_KEY < that-file
  gh variable set AGENT_UPDATE_PUBLIC_KEY --body '$public'

Keep a copy of the private key offline. Do not commit it.
MSG
