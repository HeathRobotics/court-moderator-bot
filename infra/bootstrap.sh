#!/usr/bin/env bash
# One-time setup for Court Moderator on Azure. Safe to re-run (every step is idempotent).
# Run from the repo root by an operator signed in with `az login` (Owner on the subscription)
# and `gh auth login` (admin on the GitHub repo).
#
# Creates: resource group, SQL admin Entra group, base infrastructure (identity, Key Vault, SQL, Container Apps
# environment — no app yet), AcrPull on the shared registry, the GitHub Actions deployer (OIDC, no secrets),
# and the GitHub environment/secrets/variables the deploy workflow reads.
set -euo pipefail

RG="${RG:-rg-court-moderator}"
LOCATION="${LOCATION:-eastus}"
REPO="${REPO:-HeathRobotics/court-moderator-bot}"
SHARED_RG="${SHARED_RG:-rg-heathrobotics-shared}"
REGISTRY="${REGISTRY:-acrheathrobotics}"
SQL_ADMIN_GROUP="${SQL_ADMIN_GROUP:-sg-court-moderator-sql-admins}"
DEPLOYER_APP="${DEPLOYER_APP:-gh-court-moderator-deploy}"

say() { printf '\n==> %s\n' "$*"; }

SUB_ID=$(az account show --query id -o tsv)
TENANT_ID=$(az account show --query tenantId -o tsv)
ME=$(az ad signed-in-user show --query id -o tsv)

say "Resource group $RG ($LOCATION)"
az group create -n "$RG" -l "$LOCATION" -o none

say "SQL admin group $SQL_ADMIN_GROUP (you + the app identity)"
GROUP_ID=$(az ad group show -g "$SQL_ADMIN_GROUP" --query id -o tsv 2>/dev/null || true)
if [[ -z "$GROUP_ID" ]]; then
  GROUP_ID=$(az ad group create --display-name "$SQL_ADMIN_GROUP" --mail-nickname "$SQL_ADMIN_GROUP" --query id -o tsv)
fi
az ad group member check -g "$GROUP_ID" --member-id "$ME" --query value -o tsv | grep -q true \
  || az ad group member add -g "$GROUP_ID" --member-id "$ME"

say "Base infrastructure (no container app yet)"
OUT=$(az deployment group create -g "$RG" -n "courtmod-bootstrap" --template-file infra/main.bicep \
  --parameters deployApp=false sqlAdminGroupName="$SQL_ADMIN_GROUP" sqlAdminGroupObjectId="$GROUP_ID" \
  --query properties.outputs -o json)
IDENTITY_PRINCIPAL=$(jq -r .identityPrincipalId.value <<<"$OUT")
KV=$(jq -r .keyVaultName.value <<<"$OUT")

say "App identity -> SQL admin group, AcrPull on $REGISTRY"
az ad group member check -g "$GROUP_ID" --member-id "$IDENTITY_PRINCIPAL" --query value -o tsv | grep -q true \
  || az ad group member add -g "$GROUP_ID" --member-id "$IDENTITY_PRINCIPAL"
ACR_ID=$(az acr show -n "$REGISTRY" -g "$SHARED_RG" --query id -o tsv)
az role assignment create --assignee-object-id "$IDENTITY_PRINCIPAL" --assignee-principal-type ServicePrincipal \
  --role AcrPull --scope "$ACR_ID" -o none

say "You can write secrets to $KV"
KV_ID=$(az keyvault show -n "$KV" --query id -o tsv)
az role assignment create --assignee-object-id "$ME" --assignee-principal-type User \
  --role "Key Vault Secrets Officer" --scope "$KV_ID" -o none

say "GitHub Actions deployer $DEPLOYER_APP (OIDC, environment: production)"
APP_ID=$(az ad app list --display-name "$DEPLOYER_APP" --query "[0].appId" -o tsv)
if [[ -z "$APP_ID" ]]; then
  APP_ID=$(az ad app create --display-name "$DEPLOYER_APP" --query appId -o tsv)
fi
SP_ID=$(az ad sp show --id "$APP_ID" --query id -o tsv 2>/dev/null || az ad sp create --id "$APP_ID" --query id -o tsv)
# GitHub may present either subject format: by name, or by immutable owner/repo ids.
OWNER_ID=$(gh api "repos/$REPO" --jq .owner.id)
REPO_ID=$(gh api "repos/$REPO" --jq .id)
for cred in "github-production|repo:$REPO:environment:production" \
            "github-production-ids|repo:${REPO%%/*}@$OWNER_ID/${REPO#*/}@$REPO_ID:environment:production"; do
  name=${cred%%|*}; subject=${cred#*|}
  if ! az ad app federated-credential list --id "$APP_ID" --query "[].subject" -o tsv | grep -qxF "$subject"; then
    az ad app federated-credential create --id "$APP_ID" --parameters "{
      \"name\": \"$name\",
      \"issuer\": \"https://token.actions.githubusercontent.com\",
      \"subject\": \"$subject\",
      \"audiences\": [\"api://AzureADTokenExchange\"]
    }" -o none
  fi
done
RG_ID=$(az group show -n "$RG" --query id -o tsv)
for role in Contributor "Role Based Access Control Administrator"; do
  az role assignment create --assignee-object-id "$SP_ID" --assignee-principal-type ServicePrincipal \
    --role "$role" --scope "$RG_ID" -o none
done
az role assignment create --assignee-object-id "$SP_ID" --assignee-principal-type ServicePrincipal \
  --role AcrPush --scope "$ACR_ID" -o none

say "GitHub environment, secrets and variables on $REPO"
gh api -X PUT "repos/$REPO/environments/production" >/dev/null
gh secret set AZURE_CLIENT_ID -R "$REPO" --env production -b "$APP_ID"
gh secret set AZURE_TENANT_ID -R "$REPO" --env production -b "$TENANT_ID"
gh secret set AZURE_SUBSCRIPTION_ID -R "$REPO" --env production -b "$SUB_ID"
gh variable set AZURE_RESOURCE_GROUP -R "$REPO" --env production -b "$RG"
gh variable set SQL_ADMIN_GROUP_NAME -R "$REPO" --env production -b "$SQL_ADMIN_GROUP"
gh variable set SQL_ADMIN_GROUP_ID -R "$REPO" --env production -b "$GROUP_ID"

cat <<EOF

Bootstrap complete.
Next (docs/deploy.md):
  1. Add the three secrets to Key Vault $KV (commands in docs/deploy.md, step 2).
  2. Run the Deploy workflow (push to main, or: gh workflow run deploy.yml -R $REPO).
  3. Run infra/bind-domain.sh to attach moderator.heathrobotics.io.
EOF
