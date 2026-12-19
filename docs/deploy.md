# Deploying Court Moderator to Azure

Public webhook: `https://moderator.heathrobotics.io/sms/inbound`
Portal and public pages: `https://portal.heathrobotics.io` (`/privacy`, `/terms`, `/signup`), served by the same app.

## What runs where

| Piece | Azure resource | Notes |
|---|---|---|
| API + moderation worker | Container App `ca-courtmod-api` (Consumption) | Scales to **zero** after 30 idle minutes; an inbound text wakes it. **Max 1 replica** (the audit-floor lock is process-wide). |
| Database | Azure SQL **Basic** `courtmoderator` (Central US — East US refuses new SQL servers) | Always on. Twilio does not retry a timed-out webhook, so the database must never be paused when a text arrives. Passwordless (Entra only). |
| Secrets | Key Vault `kv-courtmod-*` | Written by the operator only; the app reads them through its managed identity. |
| Shared number | Container env `Twilio__PlatformNumber` (`+12075315825`, set in `infra/main.bicep`) | Not a secret. Every case texts from this one number; new cases get a `CaseNumber` row with it. |
| Images | Shared registry `acrheathrobotics` | |
| Logs | Log Analytics, 1 GB/day cap, 30-day retention | |
| DNS | `heathrobotics.io` zone in `rg-heathrobotics-shared` | CNAME + TXT `asuid.` for `moderator` and `portal`; free managed TLS certificates. Bind the portal with `HOST=portal.heathrobotics.io CERT_VAR=PORTAL_CERTIFICATE_ID ./infra/bind-domain.sh`. |

Resource group: `rg-court-moderator` (East US). Expected Azure cost: about $5–7/month, mostly the SQL Basic database.

## First-time setup

### 1. Bootstrap (once)
Needs `az login` (subscription Owner), `gh auth login` (repo admin) and `jq`.

```bash
./infra/bootstrap.sh
```

This creates the resource group, the SQL admin group (you + the app identity), the base infrastructure without the app, AcrPull on the shared registry, the GitHub Actions deployer (OIDC — no stored credentials), and the `production` GitHub environment with its secrets and variables.

### 2. Add the secrets to Key Vault
Run these yourself, so the keys never pass through chat, logs or GitHub. `read -s` keeps them out of shell history.

```bash
KV=$(az keyvault list -g rg-court-moderator --query "[0].name" -o tsv)
read -rs -p "Twilio Account SID: " v && az keyvault secret set --vault-name "$KV" -n twilio-account-sid --value "$v" -o none; echo
read -rs -p "Twilio Auth Token: "  v && az keyvault secret set --vault-name "$KV" -n twilio-auth-token  --value "$v" -o none; echo
read -rs -p "Anthropic API key: "  v && az keyvault secret set --vault-name "$KV" -n anthropic-api-key  --value "$v" -o none; echo
# Sign-in code HMAC key: generated here, never displayed.
v=$(openssl rand -base64 32) && az keyvault secret set --vault-name "$KV" -n auth-otp-key --value "$v" -o none
# Operator phone numbers, comma-separated E.164 (e.g. +1XXXXXXXXXX,+1YYYYYYYYYY).
read -rs -p "Operator phones (E.164, comma-separated): " v && az keyvault secret set --vault-name "$KV" -n admin-phones --value "$v" -o none; echo
unset v
```

Rotate a secret by setting a new version, then restart the app (`az containerapp revision restart`), or just let the next deploy pick it up.

### 3. Deploy
Merge to `main`, or run it by hand:

```bash
gh workflow run deploy.yml -R HeathRobotics/court-moderator-bot
```

The workflow runs tests, builds and pushes the image, deploys Bicep (which applies EF migrations on app start), and hits `/health`.

### 4. Attach the domain (once, after the first deploy)
```bash
./infra/bind-domain.sh
```

### 5. Create the first case
There is no sign-up flow yet. Fill in the parents' names and phones in `infra/seed-case.sql` (it refuses to run while the `+1XXXXXXXXXX` placeholders remain), then run it. It creates a user for each phone (reusing existing users), an Active case with a free 4-digit ShortId, and both parties on the shared platform number, and prints the case id and ShortId. The portal (Phase B/C) will replace this script.

```bash
SQL=$(az sql server list -g rg-court-moderator --query "[0].name" -o tsv)
MYIP=$(curl -fsS https://api.ipify.org)
az sql server firewall-rule create -g rg-court-moderator -s "$SQL" -n operator-temp --start-ip-address "$MYIP" --end-ip-address "$MYIP" -o none
sqlcmd -S "$SQL.database.windows.net" -d courtmoderator --authentication-method ActiveDirectoryDefault -i infra/seed-case.sql
az sql server firewall-rule delete -g rg-court-moderator -s "$SQL" -n operator-temp
```

`sqlcmd` here is the Go version (`brew install sqlcmd`); it signs in with your `az login`.

### 6. Twilio
1. Use the shared platform number (`+12075315825`) for every case. There is no per-case number purchase; buy a number only once, for the platform.
2. Register **A2P 10DLC**: a brand plus a campaign under a Messaging Service, and add the number to that service. This takes days to weeks, and carriers filter unregistered traffic, so start early.
3. On the Messaging Service (or the number), set **"A message comes in"** to Webhook, `POST`, `https://moderator.heathrobotics.io/sms/inbound`.
4. Text the platform number from one party's phone; it should arrive (moderated) on the other's.

### 7. Prove the Claude schema against the live API (once)
```bash
CM_LIVE_ANTHROPIC=1 ANTHROPIC_API_KEY=... dotnet test --filter LiveAnthropicSmokeTests
```

## Portal

URLs:
- `https://portal.heathrobotics.io/` landing page
- `https://portal.heathrobotics.io/signup` parent sign-up (needs an invitation code)
- `https://portal.heathrobotics.io/app/signin` sign-in (texted code)
- `https://portal.heathrobotics.io/app/admin/invitations` invitations (operators only)

Secrets: sign-in uses the `auth-otp-key` and `admin-phones` Key Vault secrets from [step 2](#2-add-the-secrets-to-key-vault).

> **Before the first deploy that includes the portal, add both secrets.** Production was set up before they existed. Run the `auth-otp-key` and `admin-phones` commands from [step 2](#2-add-the-secrets-to-key-vault). Without them the revision fails to provision (the Bicep references both secrets), and the app refuses to start without `Auth:OtpKey`.
>
> Pre-check before every manual deploy. It checks every secret the Bicep references, prints only their names (never their values), and exits non-zero if any is missing, so you can chain the deploy after it with `&&`:
>
> ```bash
> KV=$(az keyvault list -g rg-court-moderator --query "[0].name" -o tsv)
> ( missing=0
>   for s in twilio-account-sid twilio-auth-token anthropic-api-key auth-otp-key admin-phones; do
>     if az keyvault secret show --vault-name "$KV" -n "$s" --query name -o tsv >/dev/null 2>&1
>     then echo "ok: $s"; else echo "MISSING: $s"; missing=1; fi
>   done
>   exit $missing ) || { echo "STOP: add the missing secrets (step 2) before deploying"; false; }
> ```
>
> The subshell keeps `exit` from closing your terminal. Secret names must match `secretNames` in `infra/main.bicep`.
>
> If a deploy right after adding a secret fails with `Unable to get value using Managed identity ... timeout after 5s`, the live revision keeps serving; run the same deploy again.

> **Do not invite real parents until the Messaging Service's campaign covers 2FA (sign-in codes): move it to a Low Volume Mixed campaign that includes the 2FA use case.**

Inviting a family:
1. Sign in as an operator, open Invitations, and create a code (add a note to remember who it is for).
2. Send the ready-made line: "Sign up at portal.heathrobotics.io/signup with invitation code <CODE>. It expires on <date>."
3. The parent signs up and starts the case.
4. They give the join code to the other parent, who either signs up and joins in the portal or texts `JOIN <code>`.

Proxy trust: forwarded headers (client IP, scheme) are trusted on the assumption of exactly one proxy, the Container Apps ingress. Putting Front Door or a CDN in front requires revisiting `ForwardLimit` first.

## Auto-answers

A clean, purely factual question to the other parent (work schedule, custody schedule, child support, alimony) is answered from the case's own record instead of being relayed, when the record has a checked answer. The asker gets the answer by text with its source and date, the other parent gets a notice and can correct it, and both see it in the portal history as "Answered automatically". Anything heated, unclear, or without a supported answer is relayed as usual.

- **Switch:** `AutoAnswers__Enabled` (set to `true` in `infra/main.bicep`). Turn it off without a deploy:

  ```bash
  az containerapp update -g rg-court-moderator -n ca-courtmod-api --set-env-vars AutoAnswers__Enabled=false
  ```

  Set it back to `true` the same way. Note that the next Bicep deploy resets it to the value in `main.bicep`.
- **Backfill:** the fact worker extracts facts from earlier delivered messages automatically on first start. Watch its logs before relying on answers; a case is only answered once its earlier messages are processed.
- **Undelivered answers:** the answer text to the asker requests a Twilio status callback. If the carrier reports it `undelivered` or `failed`, the question is relayed to the other parent after all, and a `question.auto-answer-failed` floor event (reason `asker_sms_undelivered`) records why.
- **Answers never confirmed sent:** on startup the worker relays any question whose answer was saved 2 minutes to 1 day ago but has no Twilio SID (the process stopped mid-send), with reason `asker_sms_unconfirmed`. A send that times out is relayed with reason `asker_sms_delivery_unknown`; one Twilio refuses, with `asker_sms_failed`.
- **Model cost:** one extraction call per delivered message, plus one answer call per question that is answered. Both default to the moderation model (`Facts:ExtractionModel` and `Facts:AnswerModel` override it).

## Day to day
- **Deploy:** merge to `main`.
  - If Azure login fails with `AADSTS700213 ... No matching federated identity record`, GitHub has changed the subject format it presents. Add the subject from the error as another federated credential on `gh-court-moderator-deploy` (`infra/bootstrap.sh` creates both the name-based and the id-based forms).
- **Logs:** Azure portal → `ca-courtmod-api` → Log stream, or Log Analytics (`ContainerAppConsoleLogs_CL`).
- **Cold start:** the first text after an idle period wakes the app, which takes a few seconds and stays within Twilio's 15-second limit. If cold starts ever cause trouble, set `minReplicas: 1` in `infra/main.bicep` (a few dollars a month).
- **Never raise `maxReplicas` above 1** until the audit floor gets a database-level lock (`sp_getapplock`).
