# App generation and builds

The top-level **Chat & images / Generate app** navigation opens `/apps`. From chat, app projects open in a separate tab to preserve the unsent chat draft; the composer Mode selector contains only Chat and Images. Each signed-in user has private projects with a fixed Website or Android target. Submit requests and preview or download completed outputs from **Assets**. Follow-up requests can be queued while a build is running; they execute in submission order using the latest successful source snapshot and successful build instructions available when each starts. Earlier successful assets remain downloadable when a later build fails or is cancelled.

## Models and retries

The Model picker defaults to `gpt-6-astra` and also lists `gpt-5.6-sol`. New build and retry requests that omit a model also use `gpt-6-astra`. Selection is saved with each queued build and displayed in its history; switching the picker cannot change an already queued request. Model drafts stay with each project in the current browser tab. Normal Chat mode still uses Sol. Older queued builds without a model field retain the previously configured chat deployment.

For Astra app builds, `AppBuild:AstraMaxContextCharacters` defaults to 1,000,000 (configurable from 256,000 to 1,000,000). It covers the assembled request, saved source and included successful history, including when Astra uses a custom deployment name. Sol app builds keep their 256,000-character input default. This is an application **character** allowance, not a tokenizer-based 1M-token budget or a request to change the provider's context window. Image token accounting and the deployment's combined input/output token limit remain provider-defined. The composer still accepts 8,000 characters and one reference image; source/history retention limits are unchanged. Context size and output-token limits are independent.

The original shared endpoint returned HTTP 404 `DeploymentNotFound` for `gpt-6-astra`. Astra is now enabled through its own `AppBuild:ModelConnections:gpt-6-astra` override at `https://foundary-apps.cognitiveservices.azure.com/openai/v1/responses`, deployment `gpt-6-astra`. A minimal live streaming request completed successfully through the application's Responses client on September 20. The verified connection was merged into the cloud Key Vault configuration and Astra removed from `AppBuild:UnavailableModels`; it is now the app-generation default. Readiness otherwise checks configuration, not a live generation. The Astra check did not generate or compile a full app.

Failed builds have a **Retry build** button. Select an available model, then confirm the new potentially billable attempt. Retry reuses the failed prompt and latest successful source; the failed record and earlier assets remain intact. Retries consume the same rate, daily and project quotas as other builds. Repeating the retry request for one failure returns the already-created attempt instead of starting duplicates. A retry that itself fails can be retried from its own history row. Queued, running and successful builds cannot be retried.

## Image inputs

Use **Add image**, paste, or drop one PNG/JPEG into the build composer (up to 20 MiB). The attachment preview can be removed before submission. Images stay with each project's unsent draft in the current tab, including across project switches and refreshes of saved build status; reloading or closing the tab clears unsent drafts. Failed submissions keep the attachment; a confirmed queued submission clears it. An image without text uses: "Build an app based on this reference image, matching its layout and visual design."

Each queued request stores its own image privately in the existing Work blob container, not Table metadata or queue messages. The worker supplies that reference to the model on each generation/repair attempt. Failed-build retries copy the same image into the new attempt. A later follow-up may attach a different reference; previous images are not automatically re-sent, although successful source and instructions are reused. The reference guides generation and is not automatically packaged into website or APK assets.

Only the project owner can view saved reference thumbnails. File signatures and size are validated server-side, not trusted from filenames or MIME headers. Model readiness reports `supportsImages`; attaching an image to a model without that capability is rejected, including retries of image-bearing builds. JSON text submissions remain supported; image submissions use multipart fields `prompt`, `model`, `expectedBuild` and `image` on the existing build endpoint.

References remain in build history after success, failure or cancellation and are removed with the project, subject to storage soft-deletion retention. Deleting a generated download does not delete the request's reference. Abandoned uploads that never committed a build are cleaned up after one day by the dispatcher. No new Azure resource is required. Uploaded images are sent to the selected model provider and may affect model usage charges.

## Queues and cancellation

While a project has active work, the composer remains available and its submit action becomes **Queue follow-up**. Model selection is saved independently with each request. Only the head of a project's queue is published for execution; completion, failure or cancellation advances to the next queued request. A failed or cancelled predecessor contributes no source or instructions to the next build. Remaining requests continue from the last successful version, or from an empty project if none succeeded. Existing submission limits still apply, including two requests per minute and ten per UTC day.

Use **Cancel queued build** or **Cancel build** in the build history and confirm. The owner-only `POST /api/projects/{id}/builds/{buildId}/cancel` endpoint returns 200 for a queued cancellation and 202 when a running build is **Cancelling**. Repeated cancellation is safe. Cancelling a queued request prevents its model call unless execution won the race, in which case running cancellation is requested instead. A finished build returns a conflict and is not removed.

Running workers check saved cancellation state approximately every two seconds and cancel the model request or sandbox operation. The sandbox requests a stop for its execution; stop is best-effort, and an interrupted startup or unavailable management API can leave the container running until its platform deadline. A startup already submitted may take up to 30 seconds to return its execution ID before the stop request. A model provider can continue processing after a client disconnect. Usage already incurred may still be charged, and cancelled submissions do not refund rate, daily or project limits.

Cancelled builds retain their history but never replace the successful source or publish new assets if cancellation wins the completion transaction. Private partial outputs are cleaned up, with failed cleanup retried by the dispatcher. Other queued builds are not cancelled automatically. If a worker disappears while cancelling, the dispatcher finalizes cancellation after the existing build lease expires, rather than repeating the model request. Project and asset deletion remain blocked until all queued/running/cancelling work is finished or cancelled.

## Website previews

Successful website ZIP assets have a **Preview** action. It opens the compiled `site/index.html` in a resizable-to-viewport dialog with its bundled CSS, JavaScript, module imports, images and fonts. **Reload preview** issues a fresh link. Existing website builds can be viewed without regeneration. Android APKs remain download-only.

Previews reuse the existing web Container App, private Work blob container and Data Protection keys; no new Azure resources, containers or public storage are provisioned. Files are read on demand from the stored ZIP, with an 8 MiB per-file cap and existing archive limits. Requests incur normal Container Apps and Blob read/bandwidth usage. Source files and build logs are never served through the preview route.

The owner must sign in to create a preview link. Links are encrypted, scoped to one project's build asset, and expire after 15 minutes. They are bearer capabilities: anyone with the complete link can read that compiled site's files until expiry. Do not share or log these URLs. Each resource request rechecks the project owner and asset record, so deleting the asset or project revokes further access. Signing out does not revoke an already issued link before expiry.

HTML runs with `sandbox="allow-scripts"`, without `allow-same-origin`, both on the iframe and in its response CSP. Generated code has no portal DOM, cookie or browser-storage access. Script/style/image/font connections are restricted to that preview's own file prefix and selected data/blob media; external APIs/CDNs, portal APIs, forms, nested frames, workers, popups and top navigation are blocked in the preview. Apps that assume localStorage, authentication or external services may not fully function here; download the ZIP to test those features under separately isolated hosting. This is built-in static preview hosting, not a permanent public deployment or backend hosting service.

## Deleting assets

Each download in **Assets** has a trash button with a confirmation naming the file. Deleting one asset removes only that download, not the build record, other assets or the private source snapshot used for follow-ups. Deleting the standalone APK does not remove the APK inside an existing ZIP; delete that ZIP separately if needed. Even after deleting all downloads, the latest successful source remains available to future builds.

Both individual asset deletion and **Delete project and assets** require ownership and are disabled while the project has an active build. The asset DELETE endpoint uses the same authenticated path as its download. Metadata removal and a cleanup marker are committed atomically, so concurrent changes return a conflict rather than overwriting newer state. Downloads stop being available through the portal immediately after that commit; the dispatcher retries failed blob cleanup. Deletion cannot be undone in the portal. Storage soft-deletion retention can keep underlying bytes for the account's retention period.

## Failure diagnostics

New failures include a safe stage/code, such as `[generation/output_token_limit]`, `[generation/provider_http]` or `[sandbox/timeout]`, and an actionable explanation. An output-token failure means the model could not finish the patch within the configured budget, including any reasoning tokens. The former hard-coded 6,000-token budget is replaced by `AppBuild:MaxOutputTokens`, default 32,768, with an allowed range of 1,024-65,536. Larger budgets can increase cost, and deployment-specific provider limits still apply. Review that setting or split unusually large requests into follow-ups; incomplete JSON is never published or automatically retried.

App generation accepts up to 256,000 response characters, independently of regular chat's 12,000-character limit. The build parser permits at most 8 MiB of provider data and 2 MiB per SSE event so escaped source patches fit while remaining bounded. Normal chat retains its 2 MiB total and 256 KiB event limits. Generated source is still capped at 64 files and 128 KiB. Background app model requests use `AppBuild:ModelTimeoutSeconds` (default 480, range 30-600); the overall 14-minute worker deadline still bounds all attempts and compilation. Regular chat's configured timeout is unchanged.

The worker writes structured console events and stores `FailureStage`, `FailureCode`, `ExceptionType`, `Attempt`, `ElapsedMs`, `CompletedAt` and, when available, `UpstreamStatus` and `OutputCharacters` on the build's Table record. These diagnostics exclude prompts, generated source, provider error bodies, credentials and SAS URLs. Saved failure metadata remains available after Azure removes a job replica. The owning user's build history remains the source of truth: a handled failed build can have an Azure job execution status of `Succeeded` because the worker successfully recorded the failure.

Older failures cannot be retroactively diagnosed from their generic error. The previous shared 12,000-character response limit could reject valid larger code patches, but that does not prove it caused any particular historical failure. Review the new reason before using **Retry build**; this starts another potentially billable attempt. Neither deployment nor failure reporting automatically retries failed requests.

## Supported outputs

- Website: static HTML/CSS/JavaScript bundled by Vite. The ZIP contains `site/`, source files, a reproducible package definition, and a build log. No server-side database or public hosting is provisioned for generated apps.
- Android: native Java using Android platform APIs, SDK 35, minSdk 26, JDK 17 and Gradle 8.11.1. Assets include a directly downloadable debug APK and a ZIP with source/build files. These are debug builds, not Play Store-signed releases. Each sandbox can generate its own debug signing key; uninstall a previous debug build if Android rejects an update due to a different signature.
- Arbitrary frameworks, third-party dependencies, custom Gradle scripts, iOS builds, app-store publishing, and user-supplied signing keys are not supported by this first version.

Generated applications need user review and testing. Compilation is not proof that every requested feature is correct or that the app is safe to distribute. Test an APK in an emulator before installing on a personal device. ZIP downloads can contain active JavaScript; built-in website previews execute only in an opaque-origin sandbox with restricted capabilities, never with the portal's authenticated browser origin.

### Android name and icon

Describe the desired name and launcher icon in the build request, for example: "Name it Orbit Notes and use a purple diamond launcher icon." New Android projects are instructed to generate app-specific branding; follow-ups preserve it unless a change is requested. Existing projects can receive the same request as a follow-up. Download and install the newly built APK; previously generated APK files are unchanged.

The fixed manifest references `@string/app_name` in `app/src/main/res/values/strings.xml` and `@mipmap/ic_launcher` for both normal and round launcher icons. The adaptive icon lives in `app/src/main/res/mipmap-anydpi-v26/ic_launcher.xml`, with an Android vector foreground in `app/src/main/res/drawable/ic_launcher_foreground.xml`. Generated XML can customize these resources without changing permissions, Gradle, package ID or signing. Binary PNG/SVG launcher assets are not supported by the source-file contract; image references can guide the generated vector design.

Projects that omit branding still compile with a default name and visible Frame icon. Source ZIPs contain those fallback resources as well as custom resources, without duplicate entries. Both native and container compilers were verified with default and customized fixtures, including compiled APK label/icon inspection and complete source archives. These checks do not call a model.

## Cost controls

Azure Container Apps **Consumption Jobs** are used instead of custom Dynamic Sessions. Custom Dynamic Sessions use dedicated E16 capacity and are generally a poor fit for low traffic. These jobs have no ready-container pool or idle build instances. Cold starts are expected.

- One active build workflow globally; requests queue within each project without blocking the composer. Only one request per project is eligible at a time.
- At most three model iterations per request, with at most one sandbox execution per iteration.
- Default output budget of 32,768 tokens per model request, including reasoning where applicable. `AppBuild:MaxOutputTokens` is the operator-controlled build-only setting; regular chat is unchanged.
- Orchestrator deadline: 14 minutes; platform job limit: 15 minutes, no platform retries.
- Model request deadline: eight minutes for app builds by default, always bounded by the remaining orchestrator deadline. Cancellation remains active during generation.
- Sandbox compile deadline: five minutes; platform sandbox limit: seven minutes, no retries.
- Ten build requests per account per UTC day, two submissions per minute, 20 visible projects per account and 30 builds per project.
- Up to 64 generated files, 128 KiB source, 64 MiB compressed artifacts. A successful source snapshot is reused rather than regenerating every file.
- Existing private Blob/Table/Queue storage is reused. The existing scheduled dispatcher recovers undelivered work and expired jobs. Registry storage and image builds, Blob transactions/storage, model tokens and active jobs still incur charges. These application limits are not an Azure monetary spending cap.

## Security boundaries

The trusted orchestration job holds model credentials and a managed identity. It asks the model for bounded JSON file patches; the model never receives cloud credentials. A separate manual sandbox job runs the trusted builder, with compilation under UID 10001 and a sanitized environment. It has no app configuration mount and only a registry-pull identity configured with `lifecycle: None`, unavailable inside its containers.

Each sandbox gets short-lived user-delegation SAS URLs for one input blob and one output blob, not account keys or container-wide access. Generated files cannot change build tools, dependency manifests, Android permissions or entry commands. Android builds use a prepopulated offline Gradle cache. Web builds cannot add Vite config/plugins or npm lifecycle scripts. Generated code is compiled, not deliberately executed by the trusted worker. Do not expand the allowed build-script surface without reassessing isolation and outbound network controls.

The sandbox is a separate job, not a dedicated Hyper-V Dynamic Session. Outbound networking is not fully denied by the platform; the controlled offline build surface and absence of runtime cloud identity are important constraints. This implementation is not an unrestricted cloud shell for adversarial code execution.

Downloads require the project's owner session and use `application/octet-stream`, `Content-Disposition: attachment`, no-store, nosniff, and a sandbox CSP. Raw Blob URLs and SAS values are not returned to the browser. Project deletion hides access first, then deletes associated blobs and records; the dispatcher retries cleanup. Storage soft deletion can retain bytes under the account's configured retention policy.

If a worker dies after generation started, recovery marks the build interrupted rather than automatically repeating potentially billable model calls. Previously completed builds are retained. A queue submission response can be uncertain if the browser disconnects: refresh the project's builds before sending again.

## Deployment

Build this directory's Dockerfile with this directory as context. The image contains Vite, Android command-line tools, SDK 35, Gradle and a prewarmed dependency cache. Its image build compiles a minimal Android app. Runtime fixture tests should verify both targets under the unprivileged builder, not only the image-build warmup.

Deploy `infra/app.bicep` with `builderImageTag` as well as `imageTag` and the existing pinned `configurationSecretVersion`. An empty builder tag disables the feature and omits new resource creation; it does not delete already-created jobs. `infra/builds.bicep` owns the `appbuilds` queue, `imagechat-appbuilder`, `imagechat-sandbox`, registry-only identity and a custom role limited to starting/stopping the sandbox. Always preview with `what-if` first. New role assignments may take time to propagate to ACR.

By default, app-building models share the `Foundry:Chat` endpoint and authentication but use the saved model ID as the deployment name. `AppBuild:Models` is the server-side allowlist. For a different endpoint, deployment name or credentials, supply a complete `ChatModelOptions` configuration under `AppBuild:ModelConnections:<model-id>` in the Key Vault configuration secret. Local development can load the same secret into memory using a nonsecret URI reference; see [Key Vault configuration](../README.md#key-vault-configuration). Do not store API keys in local configuration or commit them. `AppBuild:UnavailableModels` disables known unavailable deployments; remove an entry only after verifying its connection. Update both web and orchestration jobs using the same secret version. The builder applies `AppBuild:MaxOutputTokens` (default 32,768) to its cloned connection, including per-model overrides. Astra's input default is 1,000,000 characters; other models retain 256,000. Set build budgets under AppBuild, not under Foundry:Chat or ModelConnections. Regular chat defaults remain unchanged. No new model deployment is provisioned.

## Testing

Run the existing .NET test suite with `IMAGECHAT_AZURITE=1` and Azurite listening on its default ports before starting cloud tests. `tests/AppBuildTests.cs` covers source restrictions, owner isolation, daily/transactional workflow behavior, API downloads, duplicate queue notifications, source reuse, bounded repair attempts, interruption recovery and redacted persistent diagnostics. It also checks the Astra default, per-asset deletion security, active-build blocking, retained source/history and retryable blob cleanup. Preview coverage includes owner/header checks, token expiry, asset revocation, restricted archive paths, symlinks and oversized entries. Queue/cancellation tests cover ordered follow-ups, execution-time source selection, owner/header checks, cancellation during model and sandbox calls, publication races, queue advancement and retained quotas. `tests/ResponsesChatClientTests.cs` checks independent chat/build response bounds and safe provider/incomplete-response errors. No model requests are made by these tests.