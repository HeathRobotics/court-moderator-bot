#!/usr/bin/env bash
# Attaches the public hostname to the container app with a free managed TLS certificate.
# Run once after the first successful Deploy workflow. Safe to re-run.
#   1. CNAME  moderator -> <app>.<env>.eastus.azurecontainerapps.io   (Azure DNS zone heathrobotics.io)
#   2. TXT    asuid.moderator -> environment's domain verification id
#   3. Add the hostname, issue the managed certificate, bind it (SNI)
#   4. Save the certificate id as a GitHub variable so every later deploy keeps the binding
# Portal: HOST=portal.heathrobotics.io CERT_VAR=PORTAL_CERTIFICATE_ID ./infra/bind-domain.sh
set -euo pipefail

RG="${RG:-rg-court-moderator}"
REPO="${REPO:-HeathRobotics/court-moderator-bot}"
ZONE="${ZONE:-heathrobotics.io}"
ZONE_RG="${ZONE_RG:-rg-heathrobotics-shared}"
HOST="${HOST:-moderator.heathrobotics.io}"
APP="${APP:-ca-courtmod-api}"
CERT_VAR="${CERT_VAR:-MANAGED_CERTIFICATE_ID}"
ENV_NAME="${ENV_NAME:-cae-courtmod}"
RECORD="${HOST%.$ZONE}"

FQDN=$(az containerapp show -g "$RG" -n "$APP" --query properties.configuration.ingress.fqdn -o tsv)
VERIFY_ID=$(az containerapp env show -g "$RG" -n "$ENV_NAME" --query properties.customDomainConfiguration.customDomainVerificationId -o tsv)

echo "==> DNS: $RECORD.$ZONE CNAME $FQDN, asuid.$RECORD TXT"
az network dns record-set cname set-record -g "$ZONE_RG" -z "$ZONE" -n "$RECORD" -c "$FQDN" --ttl 3600 -o none
if ! az network dns record-set txt show -g "$ZONE_RG" -z "$ZONE" -n "asuid.$RECORD" --query "TXTRecords[].value[]" -o tsv 2>/dev/null | grep -qx "$VERIFY_ID"; then
  az network dns record-set txt add-record -g "$ZONE_RG" -z "$ZONE" -n "asuid.$RECORD" -v "$VERIFY_ID" -o none
fi

echo "==> Waiting for public DNS to resolve $HOST"
for _ in $(seq 1 30); do
  dig +short CNAME "$HOST" @8.8.8.8 | grep -q "$FQDN" && break
  sleep 10
done

echo "==> Hostname + managed certificate (can take several minutes)"
az containerapp hostname add -g "$RG" -n "$APP" --hostname "$HOST" -o none 2>/dev/null || true
az containerapp hostname bind -g "$RG" -n "$APP" --hostname "$HOST" --environment "$ENV_NAME" \
  --validation-method CNAME -o none

CERT_ID=$(az containerapp show -g "$RG" -n "$APP" \
  --query "properties.configuration.ingress.customDomains[?name=='$HOST'].certificateId | [0]" -o tsv)
gh variable set "$CERT_VAR" -R "$REPO" --env production -b "$CERT_ID"

echo "==> Done: https://$HOST/health"
curl -fsS "https://$HOST/health" && echo
