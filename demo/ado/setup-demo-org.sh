#!/usr/bin/env bash
# Sets up the Velo On-Call demo project in an Azure DevOps organization you own:
#   1. creates the project (Agile process) if it doesn't exist,
#   2. pushes the demo shop and its two pipelines to the project's repo, if the repo is still empty,
#   3. creates the "Deploy Prod" and "Rollback Prod" pipelines, if they don't exist yet,
#   4. prints the pipeline ids for Velo's Voice config.
# Running it again changes nothing that's already there.
#
# Needs: bash, curl, jq, git. Environment:
#   ADO_ORG       organization name (the part after dev.azure.com/)
#   ADO_PROJECT   project name, for example "Velo Demo"
#   ADO_SETUP_PAT a PAT for this script only, with Project and Team (Read, write and manage),
#                 Code (Read and write) and Build (Read and execute). Revoke it afterwards.
set -euo pipefail
shopt -s inherit_errexit  # so a failed request inside $(...) stops the script too

: "${ADO_ORG:?Set ADO_ORG}"
: "${ADO_PROJECT:?Set ADO_PROJECT}"
: "${ADO_SETUP_PAT:?Set ADO_SETUP_PAT}"
for tool in curl jq git; do command -v "$tool" >/dev/null || { echo "$tool is required" >&2; exit 1; }; done

here="$(cd "$(dirname "$0")" && pwd)"
base="https://dev.azure.com/${ADO_ORG}"
project_enc=$(jq -rn --arg p "$ADO_PROJECT" '$p|@uri')
auth="Authorization: Basic $(printf ':%s' "$ADO_SETUP_PAT" | base64 | tr -d '\n')"

ado() { # ado METHOD URL [JSON]
  local method=$1 url=$2 body=${3:-}
  if [ -n "$body" ]; then
    curl -sS --fail-with-body -X "$method" -H "$auth" -H "Content-Type: application/json" --data "$body" "$url"
  else
    curl -sS --fail-with-body -X "$method" -H "$auth" "$url"
  fi
}

echo "1/3 Project '${ADO_PROJECT}'"
if ! project=$(ado GET "${base}/_apis/projects/${project_enc}?api-version=7.1" 2>/dev/null); then
  agile=$(ado GET "${base}/_apis/process/processes?api-version=7.1" | jq -r '.value[] | select(.name=="Agile") | .id')
  op=$(ado POST "${base}/_apis/projects?api-version=7.1" "$(jq -n --arg n "$ADO_PROJECT" --arg p "$agile" \
    '{name:$n, description:"Velo On-Call demo", visibility:"private",
      capabilities:{versioncontrol:{sourceControlType:"Git"}, processTemplate:{templateTypeId:$p}}}')")
  op_url=$(jq -r '.url' <<<"$op")
  for _ in $(seq 1 30); do
    status=$(ado GET "$op_url" | jq -r '.status')
    [ "$status" = "succeeded" ] && break
    [ "$status" = "failed" ] && { echo "Project creation failed" >&2; exit 1; }
    sleep 2
  done
  project=$(ado GET "${base}/_apis/projects/${project_enc}?api-version=7.1")
  echo "   created"
else
  echo "   already exists"
fi

repo=$(ado GET "${base}/${project_enc}/_apis/git/repositories?api-version=7.1" | jq '.value[0]')
repo_id=$(jq -r '.id' <<<"$repo")
repo_url=$(jq -r '.remoteUrl' <<<"$repo")

echo "2/3 Demo shop in repo $(jq -r '.name' <<<"$repo")"
if [ -z "$(git -c http.extraheader="$auth" ls-remote --heads "$repo_url")" ]; then
  work=$(mktemp -d)
  trap 'rm -rf -- "$work"' EXIT
  cp -R "$here/app" "$here/pipelines" "$work/"
  git -C "$work" init -q -b main
  git -C "$work" add .
  git -C "$work" -c user.name="Velo demo setup" -c user.email="velo-demo@invalid" commit -q -m "Velo demo shop and pipelines"
  git -C "$work" -c http.extraheader="$auth" push -q "$repo_url" main
  echo "   pushed to main"
else
  echo "   repo already has commits; left as it is"
fi

echo "3/3 Pipelines"
existing=$(ado GET "${base}/${project_enc}/_apis/pipelines?api-version=7.1")
pipeline_id() { # pipeline_id NAME YAML_PATH
  local id
  id=$(jq -r --arg n "$1" '.value[] | select(.name==$n) | .id' <<<"$existing" | head -n1)
  if [ -z "$id" ]; then
    id=$(ado POST "${base}/${project_enc}/_apis/pipelines?api-version=7.1" "$(jq -n --arg n "$1" --arg p "$2" --arg r "$repo_id" \
      '{name:$n, folder:"\\", configuration:{type:"yaml", path:$p, repository:{id:$r, type:"azureReposGit"}}}')" | jq -r '.id // empty')
  fi
  [[ "$id" =~ ^[0-9]+$ ]] || { echo "Couldn't create or find the '$1' pipeline" >&2; return 1; }
  echo "$id"
}
deploy_id=$(pipeline_id "Deploy Prod" "/pipelines/deploy-prod.yml") || exit 1
rollback_id=$(pipeline_id "Rollback Prod" "/pipelines/rollback-prod.yml") || exit 1
echo "   Deploy Prod: ${deploy_id}"
echo "   Rollback Prod: ${rollback_id}"

cat <<SUMMARY

Done. For this project's line in Velo's Voice config:
  "OrgId": "${ADO_ORG}",
  "ProjectId": "$(jq -r '.name' <<<"$project")",
  "RollbackPipelineId": ${rollback_id},
  "RollbackPipelineName": "Rollback Prod"
SUMMARY
