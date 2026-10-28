# Serverless Azure deployment

## Current environment

- Subscription: Visual Studio Enterprise Subscription (`d649f686-d4b3-40b0-aea5-2dc539ceea84`).
- Tenant: IBM (`ab380dd5-7747-4247-ac62-f8e359c15458`).
- Resource group: `rg-imagechat-serverless`, East US.
- Website: https://imagechat.lemonglacier-70bb8f6c.eastus.azurecontainerapps.io/login
- Storage: `azst63py4jpyygbgg`.
- Registry: `azcr63py4jpyygbgg`; web image tag: `same-tab-20261028110720` (navigation-only update, October 28, 2026). App-generation worker and compiler images use `android-branding-20261027230412` (October 27, 2026). Image-generation worker and dispatcher remain `astra-budget-20260921182504`.
- App projects: https://imagechat.lemonglacier-70bb8f6c.eastus.azurecontainerapps.io/apps ; ready revision `imagechat--0000014`.
- Key Vault: `azkv63py4jpyygbgg`.
- Configuration secret version: `81ebd79e934240d08c706bb9ce5290d7`, with the rotated `embedding-0483-resource` key for FLUX, MAI and `Foundry:Chat`; GPT-image and Astra credentials are unchanged.

There are no VMs, managed disks, Azure Files mounts, or Caddy containers in this deployment. The root Dockerfile and compose.yaml remain for optional local use.

Both **Generate app** and **Chat & images** now use ordinary same-tab navigation in both portals. The container rollout changed only the chat page HTML; its runtime settings and workers are unchanged. The VM received an atomic HTML update with a backup under `/var/backups`, without restarting its service. Reload already-open pages to pick up the change. Switching pages does not promise to preserve unsent drafts.

The login page now offers **Continue to VM portal**, an explicit same-tab link to https://framevmaxgy6k6rw7lwe.eastus.cloudapp.azure.com/login. It does not redirect automatically, transfer credentials, or share accounts/history. The independent VM project is documented in [vm-portal/README.md](../vm-portal/README.md). This web-only image overlays the updated login HTML onto the prior production image; runtime code, workers, secret references, environment and ingress were preserved. Desktop/mobile link visibility, navigation, live login and HTTPS health were verified. Include the current login source in the next full image build to retain the link.

The Android-branding release updates only `imagechat-appbuilder` (application image and compiler image reference) and `imagechat-sandbox` (compiler image). The web app, other jobs, identities, secrets, triggers and storage were preserved. A full-template what-if exposed unrelated identity/default-field drift, so that template was not applied. Both portals now support [custom Android names and launcher icons](../builder/README.md#android-name-and-icon). Real default/custom container APKs and native VM APKs passed compiled label/icon and source ZIP checks; 30 focused container unit tests and 8 VM tests passed. The 28 Azurite-dependent tests selected by the container filter were skipped because the emulator was not running. No paid model calls or user-build retries were performed.

Text chat and existing image models retain their prior configuration. The Generate app mode adds private Website and Android projects, follow-up source reuse, build history and downloadable assets. Website bundles and Android debug APKs were compiled in the real sandbox; a model-generated website and follow-up completed through the cloud queue and their artifacts were downloaded. These live checks incurred model/build charges. Desktop/mobile project screens were checked using mocked authenticated responses; those UI checks are not a signed-in production browser test. See [build targets, limits and security boundaries](../builder/README.md).

Final verification on September 20, 2026: all 721 tests passed, with no skipped tests. Live `/healthz` and `/login` return 200, anonymous `/api/projects` returns 401, and `/apps` redirects anonymous visitors to login. The deployed studio script matches the working source. The sandbox's registry identity was verified with runtime lifecycle `None` and no application secrets configured on the job.

The model/retry update subsequently passed all 726 tests, with no skips. The Apps picker temporarily defaulted to `gpt-5.6-sol` while Astra was unavailable; the current app-generation default is `gpt-6-astra`, with Sol still selectable. Failed builds can be retried with the selected available model while preserving prior records and quotas. The original shared endpoint returned 404 `DeploymentNotFound` for Astra; it is now enabled using its verified `AppBuild:ModelConnections:gpt-6-astra` override. Per-model API keys belong in Key Vault; local settings contain only a vault reference and nonsecret options.

The build-diagnostics release passed all 739 tests with no skips. It raises only app-generation responses from 12,000 to 64,000 characters, retains the 6,000-output-token budget, and persists privacy-safe stage/code diagnostics for new failures. Three investigated historical builds failed before compilation after about 30-48 seconds; the old generic handler and removed replicas prevented confirmation of their exact exception. The old character limit was independently reproduced as rejecting larger valid source responses, not proven to be the cause of those specific failures. Web and application-job image references, unchanged secret/sandbox references, ready revision, health/login 200, anonymous projects 401 and Apps login redirect were verified after deployment. No user builds were retried and no live model requests were made for this release.

The single-asset deletion and Sol-default release passed all 742 tests with no skips. Owners can delete one download using its trash button after confirmation while the project is inactive; other assets, build history and follow-up source snapshots are preserved. Asset removal and an `assetdelete` cleanup marker are committed atomically in Table Storage; the dispatcher retries failed blob cleanup. New app builds and retries without an explicit model default to `gpt-5.6-sol`; saved model selections are unchanged. Desktop/mobile synthetic browser checks covered cancellation, successful deletion, errors, active-build disabling, long filenames and deleting the last asset. Live checks verified ready web/job images, health/login 200, anonymous asset DELETE 401 and login protection for the Apps page/script. No production assets were deleted, and no authenticated production-browser deletion or model generation was performed for this release.

The queued-follow-up and cancellation release passed all 750 tests with no skips. Requests can queue within an active project and run in submission order, using the latest successful source when execution starts. Owner-only cancellation immediately marks queued requests cancelled, or marks running requests cancelling until the worker observes it and cancels the model/sandbox operation. Only the project's queue head is eligible for execution; cancellation/completion races use conditional transactions, and cancelled outputs cannot replace successful source. Existing rate/daily/project quotas remain in force and are not refunded. The compiler stop request is best-effort, so in-flight provider usage can still be charged. See [queues and cancellation](../builder/README.md#queues-and-cancellation).

Desktop/mobile synthetic browser checks verified follow-up submission during execution, queued/running cancellation, confirmation dismissal, error handling and draft preservation. The release was deployed after confirming no active app builds. Ready web/job images, unchanged secret/sandbox references, health/login 200, projects 401, Apps login redirect and anonymous cancellation 401 were verified live. No real build was submitted, retried or cancelled during release verification; stopping an actual provider or Azure sandbox execution was not exercised live.

The Astra configuration update on September 20 corrected the local JSON nesting and used the compatible endpoint `https://foundary-apps.cognitiveservices.azure.com/openai/v1/responses` with deployment `gpt-6-astra`. One minimal live request through the application's Responses client returned HTTP 200 and a validated streaming completion. The saved cloud connection was compared with the tested local connection without printing keys; other Foundry settings were unchanged. Web and workers now pin the new secret version above, and web revision `imagechat--0000009` was restarted to load it. Health/login and authentication checks passed. No application image rebuild, full app generation, user-build retry or data deletion was performed during that secret-only update.

The website-preview release passed all 751 tests with no skips. It makes Astra the default for new app builds, adds top-level Chat & images / Generate app navigation, and adds **Preview** to website ZIP assets. It reuses the existing web Container App, private Blob archive and shared Data Protection keys; no new Azure resource or public storage is required. Preview links are 15-minute build-asset-scoped bearer capabilities, served inside an opaque-origin script sandbox. Bundled files work; portal APIs, cookies, parent DOM, browser storage and external services are unavailable to generated code. This is built-in static preview hosting, not permanent public hosting. See [preview behavior and limits](../builder/README.md#website-previews).

Standalone Chromium verified the real local application with synthetic data: desktop/mobile interaction and reload, JS module imports, CSS/images, cookie/storage/parent/API isolation, Astra selection and chat-draft preservation when opening app projects. Live Azure verification confirmed ready web/job images, unchanged secret/builder references, health/login 200, protected project/preview-issuance APIs 401, Apps login redirect and invalid preview links 404. No real assets or model requests were used for this release's checks; an authenticated production preview was not exercised.

The image-input release passed all 756 tests, plus standalone Chromium checks against the real local application with synthetic data. App requests accept one PNG/JPEG reference up to 20 MiB through a picker, paste or drop, including image-only requests. Each reference is saved privately, delivered to the model on generation/repair attempts, and copied for failed-build retries; later follow-ups use only their own attachment. Owner-only history thumbnails, per-project draft retention, unsupported-model blocking, upload validation and abandoned-upload recovery are covered. References are not automatically packaged into generated apps. See [image input behavior](../builder/README.md#image-inputs).

The web app, app-building worker and dispatcher were verified on the new image with the same Astra-enabled secret and unchanged sandbox image. Live health/login returned 200, project and reference-image APIs rejected anonymous access with 401, and Apps redirected to login. No production upload or paid image-bearing model call was performed during this release's verification. The initial full-suite execution stalled; the rerun with hang detection completed successfully.

The output-budget/context update addresses nine saved `generation/output_token_limit` failures that stopped after approximately 18,000-24,000 output characters. The prior hard-coded 6,000-token build budget is replaced by `AppBuild:MaxOutputTokens=32768` (validated range 1,024-65,536). App-build responses allow 256,000 characters with bounded provider/event byte sizes. `AppBuild:ModelTimeoutSeconds=480` gives background generation its own request deadline while preserving the 14-minute overall worker limit, cancellation and all submission/source quotas. Regular chat output and timeout defaults remain unchanged.

`AppBuild:AstraMaxContextCharacters=1000000` is the Astra assembled-input default, including custom Astra deployment connections; Sol app builds retain 256,000 characters. This is explicitly a **character** budget, not a tokenizer-based 1M-token context setting or a verification of the provider's advertised token window. The user prompt and saved source/history limits are unchanged. The pinned cloud secret was checked to have no overrides for these three settings, so the new image defaults apply without changing credentials.

All 321 focused parser, app-build workflow, chat-context and chat-API checks passed with no skips. One tiny live Astra request accepted `max_output_tokens=32768` and returned HTTP 200 with a completed streaming response; no full app or 1M-token provider test was performed. The combined release's web and app-building/recovery job images, ready revision, unchanged secret and public health/authentication responses were verified. Failed user builds were not modified or retried. The earlier `build-budget-20260921181925` image was built before the context follow-up but never deployed.

## Key Vault secrets

Production uses the existing `foundryconfig` JSON secret in `azkv63py4jpyygbgg`, referenced by version and fetched by the Container App/job managed identity. On October 22, this configuration was verified live without changing cloud secrets, identities or resources. Local development now supports direct SDK loading of the same JSON secret into memory through a nonsecret `KeyVault:ConfigurationSecretUri` reference and the development launcher's `--keyvault` option. All five local model API-key values were compared with the deployed secret before removing their local copies. Ordinary tests and administrator setup remain offline unless direct vault loading is explicitly requested.

`scripts/dev.ps1 check-keyvault` verified the new loader against the live vault after local key removal, without starting the server or making model requests. All 108 focused configuration/startup/authentication/chat/build checks passed. This local-development change was not redeployed: production already stores and resolves secrets through AKV. Existing NuGet advisories in the test dependency graph were reported and are not addressed by this configuration change. See [local configuration and rotation](../README.md#key-vault-configuration).

The October 22 key rotation was activated with a secret-only redeployment and restart of `imagechat--0000012`. Web, image worker and app-building worker references were verified against version `81ebd79e934240d08c706bb9ce5290d7`; application and sandbox images were unchanged. The resource's read-only `/openai/v1/models` endpoint accepted the rotated key with HTTP 200. Local Key Vault loading, public health/login and authentication checks also passed. No model generation or secret-value modification was performed.

An earlier ad hoc PowerShell validation incorrectly reported invalid key characters: case-insensitive `-match` with `[\x00-\x20\x7f-\uffff]` rejects ASCII `I` and `i` under .NET Unicode case folding in the observed environment. Use explicit character-code validation (33-126) or a case-sensitive regex. The referenced secret contained valid printable ASCII and required no trimming or replacement. Never log keys or provider response bodies during rotation checks.

## First administrator

The cloud account store starts empty. Existing local accounts, cookie keys and chat history are not automatically migrated. An operator with Storage Table Data Contributor access must create the first administrator from an interactive terminal:

```powershell
powershell -NoProfile -File scripts/cloud-admin.ps1
```

Enter the username and password directly in that terminal. Never put passwords in chat, command arguments, deployment parameters or logs. The command uses the workspace-local Azure CLI sign-in and .NET SDK when installed; it does not run the local web server. It refuses to bootstrap when accounts already exist. No server restart is required after cloud bootstrap.

Use `-Check` to validate the selected CLI tenant and display the storage target without creating an account. If authentication has expired, sign into Azure CLI with the IBM tenant first. Account validation is live against Table Storage, so administrative changes revoke sessions across replicas.

## Architecture and behavior

- Container Apps Consumption web app: 0.25 vCPU, 0.5 GiB, minimum zero and maximum one replica. Azure provides HTTPS and cold-start activation.
- Blob Storage: private images, job inputs/results and shared cookie-protection keys. Cookie keys are wrapped using a Key Vault RSA key.
- Table Storage: accounts, chats, messages, request telemetry and durable work records. Conditional updates and transactions coordinate overlapping processes.
- Queue Storage: opaque image-generation notifications. The image API returns HTTP 202 and the browser polls saved chat state. Text chat uses a separate streaming HTTP endpoint and saves partial/final replies to shared storage.
- Event-triggered Container Apps job `imagechat-worker`: runs generation outside the HTTP request, up to three job executions in parallel.
- Scheduled job `imagechat-dispatch`: every five minutes, recovers work that was committed but not delivered to the queue and reconciles expired work.
- Event-triggered job `imagechat-appbuilder`: one active app-building workflow, at most three model/repair iterations and a 15-minute platform deadline.
- Manual job `imagechat-sandbox`: disposable 1-vCPU/2-GiB build container, no mounted application secrets, and a separate registry-only identity unavailable at runtime. No warm Dynamic Sessions pool is provisioned.
- Private project snapshots and ZIP/APK assets use the existing Work blob container; metadata and daily submission quotas use the `projects` Table partition. The `appbuilds` queue dispatches work.
- Existing Foundry configuration is mounted from Key Vault secret `foundryconfig`. It is not included in the image or infrastructure outputs.

An interrupted upstream call cannot be assumed safe to repeat. Recovery avoids automatically repeating a potentially billable generation after the worker has started it; inspect saved results before manually retrying. Model access and actual image generation require a signed-in account and are not verified by `/healthz`.

HTTP probes explicitly send the public Host header so ASP.NET host filtering accepts them. Do not weaken AllowedHosts to fix probe failures.

## Costs and operations

The web app scales to zero, but this is not a zero-cost deployment. The Basic container registry has a fixed charge; storage capacity/transactions, Key Vault operations, job executions, image builds and network transfer can also incur charges. The five-minute recovery job runs even when no users visit. Foundry image-generation charges are separate. Consumption free allowances are shared across the subscription and are not a spending cap.

No paid Log Analytics workspace is provisioned. Use live Container Apps console/system logs when troubleshooting, but replicas and their logs can disappear after execution. App build failures also retain safe stage/code metadata on their Table record; see [failure diagnostics](../builder/README.md#failure-diagnostics). A job marked `Succeeded` can still represent a handled failed build: consult saved build state. Set a subscription budget and review actual spending after a representative usage period. Blob soft deletion retains deleted bytes for seven days; it is not a full backup of Table Storage. Establish a backup/export and retention policy before storing irreplaceable data.

## Redeployment

Use `main.bicep` for shared resources and `app.bicep` for the web app and jobs. Keep the same resource group and environment name to retain stable resource names. Always run `az deployment group what-if` before applying a template. Bicep may emit BCP081 warnings for recent API versions; Azure-side validation is also required.

Build a new uniquely tagged image with ACR Tasks using the repository Dockerfile, then deploy `app.bicep` with these parameters and the new `imageTag`:

```text
environmentName=azenv63py4jpyygbgg
identityName=azid63py4jpyygbgg
storageName=azst63py4jpyygbgg
vaultName=azkv63py4jpyygbgg
registryName=azcr63py4jpyygbgg
builderImageTag=appbuild-20260919232254
configurationSecretVersion=81ebd79e934240d08c706bb9ce5290d7
```

Build from credential-free source: appsettings.Local.json is excluded, but appsettings.json is included in the image. Do not build with credentials in that tracked file. The FLUX rollout used a clean archive of the source commit, leaving local uncommitted configuration untouched.

Do not print secret values during configuration updates. After uploading a new Key Vault secret version, pass its version ID as `configurationSecretVersion` to deploy the web app and worker consistently. Changing a pinned secret requires redeployment with the new version. For a secret-only update, restart the active web revision afterward: secret configuration changes alone do not create a new revision, and this app reads settings at startup. New worker executions use the updated job configuration. Leaving this optional parameter empty uses the versionless secret URL instead. Do not delete the storage account or resource group unless intentionally deleting cloud application data.

## Validation

The test suite includes local-mode regressions and Azurite-backed cloud tests for account concurrency, ownership, queued HTTP responses, duplicate delivery and recovery. Start Azurite on its default local ports and set `IMAGECHAT_AZURITE=1` when running cloud integration tests; otherwise those tests are skipped. Real Foundry generation is deliberately excluded from automated deployment smoke tests.