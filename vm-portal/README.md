# Frame VM Portal

Independent native Linux VM deployment. This project is a maintained fork of the portal checkpoint `cce0709`, not a project reference to the parent application.

## Boundaries

- Native .NET web process and persistent in-process build worker under systemd; no Docker or Container Apps.
- Local SQLite chat/build state, file-backed accounts with salted password hashes, and local generated artifacts. No Azure Storage, queues, registry or database dependency.
- Only model endpoints and the existing Azure Key Vault configuration secret are reused. A dedicated VM identity can read that secret but cannot access the existing application's storage or queues.
- Native Vite and Android builds use fixed toolchains inside networkless Linux process sandboxes with read-only shared tool caches and isolated temporary workspaces.
- Generated websites use the same restricted opaque-origin preview as the original portal. They are not given access to account cookies, local databases, AKV or VM metadata.

## Deployment

- URL: https://framevmaxgy6k6rw7lwe.eastus.cloudapp.azure.com
- VM: `frame-vm-portal`, public IP `20.121.5.13`, East US, Ubuntu 24.04 x64.
- Size: `Standard_B2ms`, 2 vCPU / 8 GiB RAM. Burstable CPU credits can limit sustained builds.
- Subscription: `d649f686-d4b3-40b0-aea5-2dc539ceea84`; resource group: `rg-imagechat-serverless`.
- Separate VNet, subnet, NIC, NSG, static public IP, 64 GiB OS disk and 128 GiB persistent data disk.
- Compute price checked at provisioning: USD 0.0832/hour, approximately USD 60.74/730-hour month. Disks, IP, network, AKV and model usage are additional. Stopping inside Linux does not deallocate compute.
- New system-assigned identity: `64f4b2a1-0ba7-48c0-aa68-48f3c521f2ae`. Its application role is Key Vault Secrets User scoped only to `azkv63py4jpyygbgg/secrets/foundryconfig`.
- The deployment script defaults to secret version `9e7f84bf215641038f99799319a51ab8` for the updated Sol and Astra endpoints. Existing deployments must update their pinned URI and restart; source changes alone do not rotate the running VM configuration. Its URI is nonsecret; secret contents are loaded into memory, never packaged with this project.
- Ports 80/443 are public for HTTPS and ACME. SSH is restricted to the operator IPv4 `/32` recorded at deployment. Update that NSG rule when the operator address changes, never to `0.0.0.0/0`.

The original Container Apps deployment and its data are unchanged. Accounts, cookies, chats, build history and artifacts are not migrated or shared. Resource-group deletion would still affect both deployments because they share the requested resource group.

The November 22 model update is deployed as `20261122044121-models`, replacing the October release's Astra default and old secret pin. Chat and new app builds/retries default to `gpt-6.1-sol`; Astra remains selectable. Live Responses checks on the VM passed for chat Sol, build Sol and build Astra using its managed identity and the updated endpoint `https://parths1229-0146-resource.services.ai.azure.com/openai/v1/responses`. The update preserved native build tools, accounts and application data; it did not generate or compile a new app. The previous application release and a root-only environment backup are retained for rollback. Existing open browser tabs must reload to pick up the new defaults.

## First administrator

From an interactive terminal with your existing SSH key loaded:

```sh
ssh -t azureuser@20.121.5.13 "sudo bash /opt/frame-vm/current/ops/admin.sh create"
```

Enter the username and password only in that terminal. No default account exists. Refresh the login page afterward; no server restart is required. To recover an existing administrator, replace `create` with `reset`. Recovery invalidates existing sessions without deleting account history. Do not use the parent project's administrator task: it manages a different account store.

The initial deployment pinned SSH host trust in the operator workspace at `.cache/frame-vm-known-hosts`. Add `-o UserKnownHostsFile=C:/src/imageChat/.cache/frame-vm-known-hosts` to reuse that file. Independently verify any changed SSH fingerprint before accepting it.

## Capabilities and limits

The VM opens **Generate app** (`/apps`) from `/` and after sign-in. **Chat & Images** is at `/chat`; the old `/index.html` URL redirects there. In **Administration → Accounts**, use **Allow Chat & Images** when creating or editing a user. Access is on by default for existing and new accounts. Turning it off hides the navigation link and blocks the page, chat history and generation, image generation and image downloads on the next request, without signing the user out or removing their data. Generate app, including project images, stays available.

- Text/image chat, persistent history, account administration and image downloads.
- Website, native Java Android, and Windows x64 desktop software generation, default `gpt-6.1-sol` with Astra selectable, image-guided requests, FIFO follow-ups, retries and cancellation.
- ZIP source/build downloads, direct debug APK downloads, individual asset deletion and project deletion.
- Custom Android app names and adaptive launcher icons through build requests, for example "Name it Orbit Notes and use a purple diamond icon." Branding uses `res/values/strings.xml` (`app_name`), `res/mipmap-anydpi-v26/ic_launcher.xml` and `res/drawable/ic_launcher_foreground.xml`. Installed application IDs and APK filenames are customizable through validated `android-app.json` metadata. Custom manifests can declare permissions and components; Gradle scripts, signing and the compiler environment remain controlled. Only XML/vector icon resources are supported, not binary PNG/SVG source assets. Missing branding uses a default name and visible Frame icon; all required fallback resources are included in source ZIPs. Request a branding follow-up and download a new APK to update an existing project.
- Built-in static website hosting through encrypted 15-minute preview links, matching the original portal. Open a fresh preview from Assets after expiration. Deleting the asset/project revokes access.
- Preview code runs with an opaque origin and restrictive CSP: no account-cookie access, browser storage, backend APIs, external network, forms, popups or workers. These are private previews, **not permanent public sites or arbitrary backend hosting**.
- Fixed Vite 6.4.1 and Android SDK 35 / Java 17 / Gradle 8.11.1 / AGP 8.9.2. No arbitrary dependencies, Gradle changes, production signing or AndroidX.
- Windows software uses a fixed .NET 10 / Windows Forms project and Microsoft framework packages only. No arbitrary NuGet dependencies, WPF, Electron, installers, drivers, services, or code signing. The Linux VM cross-compiles but never executes the generated Windows program.
- One build at a time; 3 repair attempts; 14-minute overall deadline and 5-minute compiler limit. Compiler allocation: 3 GiB RAM, 150% CPU, 256 tasks, no swap.
- 20 projects/account, 30 builds/project, 2 submissions/minute, and an administrator-configurable per-user daily quota (default 10). Cancellation does not refund quotas or provider usage already incurred.
- 64 files / 128 KiB source, 64 MiB archive for websites/Android or 128 MiB for Windows software with its bundled runtime, one PNG/JPEG reference up to 20 MiB. Model output budget 32,768 tokens; Astra input budget 1,000,000 **characters**, not tokens.

Queued builds survive restart. Interrupted running builds are marked failed instead of automatically repeating billable calls. A follow-up uses the latest successful source when it reaches the queue head. A single-instance lock protects the local process model.

## Android in-place updates

New Android builds are signed after compilation with a persistent **per-project** key. Subsequent asset builds in the same project receive increasing Android version codes and reuse that certificate. Compiler repair attempts for the same build reuse their reserved version; failed or cancelled builds can leave harmless gaps. Questions do not allocate versions. The conversation shows the version for signed Android builds, and `android-build.json` in the downloaded ZIP records the public certificate fingerprint, application ID and version code.

Keep the **application ID unchanged** to install a newer APK over a previous one and retain normal Android app data. APK filename, label and icon changes do not change signing identity. Changing the application ID creates a separate installed app. A new project, including one created from source references, gets a different signing key and is not an update channel for the original project.

APKs produced **before persistent signing was enabled** used discarded temporary keys. Their signatures cannot be recovered or changed retroactively. A one-time uninstall of that old APK may be necessary, normally removing its local data; export important data first. Once an APK signed by the new project key is installed, later same-project builds can use in-place updates. Actual device installation and application-specific data migrations still require testing.

Keys, random passwords and version ledgers are stored under `/var/lib/frame-vm/.android-signing` with root-only permissions. The compiler sandbox cannot access them: the trusted wrapper signs and verifies the finished APK after the compiler has stopped. AI context, source snapshots and asset ZIPs contain no private signing material. Missing established keys or a changed certificate cause publication to fail instead of silently switching identities.

The existing root-run VM backup includes the signing directory, and restore re-applies root-only permissions. Keep those backups off the VM and protect them as secrets. Do not remove the directory, omit it from backups, or use an old restore procedure that changes its ownership. Restoring stale data can require reconciling version counters with already-installed APKs. Project deletion leaves its signing record in protected storage for recovery; it does not expose or export the key.

`source/gradle.properties` records the framework version for reproducible source builds, and `source/SIGNING.txt` explains the signing boundary. Building that source independently generates a different debug signature and cannot update the VM-signed APK. Continue building through the original VM project for matching signatures. This is development/sideload signing, not a Play Store signing or key-export workflow.

## Questions without asset generation

In an existing project, choose **Ask AI (no assets)** under **Request mode**, then send a question. The answer is saved in the same **Conversation** history alongside builds. This mode works before the first build and after Website, Android or Windows builds, supports reference images, and reads the latest successful source, pinned reference projects and recent conversation/errors.

Questions never invoke the compiler, apply file patches, replace the successful source snapshot, or create downloadable assets. Even if the answer contains code or JSON, it remains discussion text. Choose **Build assets** explicitly when you want to apply a change; ordinary requests still default to that mode for backward compatibility. The mode is preserved in each project's in-page draft. A question queued behind a build sees the latest successful source when its turn starts. Recent answers are available to later questions and explicit builds, within the existing model context budget.

Questions do not consume the administrator-configured app-build quota. They have a separate limit of 50 submissions per account per UTC day and 100 question turns per project. Builds and questions share the existing two-requests-per-minute limit and single-worker queue. Model charges still apply; answers are bounded to 4,096 output tokens, 12,000 characters and three minutes. Failed/cancelled questions count as submissions; retries preserve question mode and repeated retries are idempotent. Responses are stored only after successful completion, not streamed live into the page. Existing cancellation and account-isolation rules apply.

The request API accepts `mode: "question"` or `mode: "build"` on JSON or multipart build submissions. Unknown modes are rejected. Quota responses include question usage/remaining separately. Admin build-quota zero blocks asset builds, not project questions. This feature is limited to the VM portal; the container deployment is unchanged. Do not roll back to a pre-question-mode release while questions are queued: older workers do not understand this mode.

## Anonymous asset links

In **Assets**, choose the Share icon for a specific file, then **Create public link**. Opening the sharing dialog alone does not publish anything. The URL opens an anonymous page containing only that asset's filename, size, expiry and download action. It does not expose the project name, conversation, prompts, other downloads, account identity or signing keys. A shared ZIP still contains everything already inside that ZIP, including source code where applicable; share it only intentionally.

Links expire after seven days. **Replace link** invalidates the previous URL; **Revoke link** disables access immediately. Deleting the asset/project also invalidates its links. Disabled or deleted owner accounts cannot serve shared downloads; re-enabling an account can restore access to its unexpired, unrevoked links. Revocation cannot recall files already downloaded or stop bytes already in flight.

These are bearer links: anyone who obtains one can use or forward it without signing in. Avoid putting them in logs or public indexes. The landing/download responses use no-store, no-referrer and no-index headers, and downloads are attachments rather than executable pages. Public sharing is download-only; it does not expose an interactive website preview. Share management remains owner-only, authenticated and CSRF-protected. Concurrent public share requests are bounded to protect VM memory.

Only a SHA-256 hash of each random 256-bit token is stored in the local `asset_shares` table, with asset/owner/expiry metadata. The token is shown when created and is not recoverable through the management API; replace the link if its URL is lost. No public blob container or Azure storage service is used. Backups include share records, so restoring a pre-revocation backup can revive an unexpired link; review/revoke links after a restore. The container deployment remains unchanged.

## Daily app quotas

Rollout status: deployed with the flexible Android manifest release. Existing usage is preserved; accounts without an override retain the default of 10.

In the VM **Administration** page, open **Accounts** and choose **App quota** beside a user. Set an integer from **0 to 1000** daily app-build submissions, then save. Existing and new accounts default to **10** until explicitly configured. A value of **0** blocks new submissions without disabling the account or changing its password, role or sessions.

The quota is shared across that user's Website, Android and Windows projects. New builds, follow-ups and new retry attempts each consume one submission when queued. Compiler repair iterations within a build do not consume additional submissions. Failed/cancelled builds are not refunded, and an idempotent repeat of an already-created retry is not charged again. Image generation and ordinary text chat are not governed by this app-build quota.

Counters reset at **00:00 UTC**. Changing a limit preserves today's usage: raising it makes additional submissions available, while lowering it below current usage leaves zero remaining. Already accepted queued/running builds are not cancelled. The existing per-minute, project-count, source-size and execution limits still apply; this is not a monetary spending cap.

The editor displays usage, remaining submissions and reset time. Users see their own quota on the build page; **Refresh projects** updates that display after an admin change or day rollover. Enforcement is server-side and transactional across submissions/retries, regardless of browser controls. The local `projects.db` stores persistent per-account overrides in `app_limits` alongside existing usage counters; the VM backup includes both. No account-file migration or usage reset is performed.

Admin-only `GET`/`PUT /api/admin/users/{id}/app-quota` uses `{ "dailyLimit": 20 }` for updates. Mutation requests require the existing CSRF header. `GET /api/projects/quota` exposes only the authenticated user's limit, usage, remaining count and reset time. This feature is VM-only; the container deployment retains its existing quota behavior.

## Android application ID and APK filename

In a new or existing Android project's build request, specify the installed package and download name, for example: "Change the application ID to com.example.orbit and name the APK Orbit-Notes.apk; keep the label and icon unchanged."

The model can create or update this root source file:

```json
{
	"applicationId": "com.example.orbit",
	"apkFileName": "Orbit-Notes.apk"
}
```

`android-app.json` is data, not an editable build script. Each field is optional: missing identity fields default to `com.frame.generated` and `app-debug.apk`; optional boolean `xposedApi` defaults to `false`. Unknown/duplicate fields, null values, paths, shell characters and reserved Windows device filenames are rejected. IDs are lowercase dot-separated identifiers with at least two segments, each beginning with a letter, at most 150 characters total. The filename uses a 1-64 character letters/digits/hyphens/underscores stem beginning with a letter or digit, followed by `.apk`.

Both the APK inside the ZIP and its standalone download use the chosen filename. Source downloads include the metadata; the fixed Gradle template also applies the same name when rebuilding from source. Existing projects without metadata retain their defaults, and subsequent builds preserve successful metadata unless explicitly changed. Older APK assets and their download names are not retroactively changed.

The installed Android application ID changes, but the Java namespace remains `com.frame.generated`. The default launcher is `com.frame.generated.MainActivity`; custom manifests may choose different components or no launcher. Labels/icons remain separate resource settings. A different application ID installs as a separate app and does not migrate the old application's data. APK filename changes alone do not change installed identity. New VM builds use persistent per-project signing and framework-managed version codes as described above; old temporary-key APKs require a one-time transition. No package ID, filename or persistent-signing support was added to the container deployment by this VM-only change.

## Flexible Android manifests, root and Xposed

The model may now generate the full `app/src/main/AndroidManifest.xml`, including permissions, hardware features, activities, services, receivers, providers, intent filters and metadata. This replaces the default manifest rather than merging the default internet-only declaration into it. Existing projects without a custom manifest keep the original fallback behavior. Custom manifests need valid XML with one application element; DTDs/external entities are rejected. These parser protections are not a permission-category allowlist. Android's compiler and operating-system rules still apply.

Use fully qualified component names, explicit exported flags and appropriate runtime permission handling. Manifest declarations do not automatically grant dangerous, special-access, signature or privileged permissions. Some features need user settings changes, a system-signed/system-installed app, device-owner provisioning or a compatible rooted device. This generator does not root devices or provide platform signing keys. Root-aware apps can use an already configured `su` provider following explicit user action, and should handle denial/missing-root states. Review generated source and test on devices you own or are authorized to modify.

For a **legacy Xposed API 82 module**, set `"xposedApi": true` in `android-app.json`. Provide a custom manifest with `xposedmodule`, `xposeddescription` and `xposedminversion` metadata, and `app/src/main/assets/xposed_init` listing the module's fully qualified entry classes. A launcher/MainActivity is optional when a custom manifest is supplied. The fixed Gradle template references the API using `compileOnly`; the APK does not contain the framework implementation. Source ZIPs include the verified API JAR, its POM and Apache 2.0 license so they can be rebuilt.

The API is pinned to the official `rovo89/XposedBridge` publication commit `79f70cf567fdb42f83313f6cad97a6ffc878f3ac`, version 82, with SHA-256 verification during `ops/install-xposed.sh`. Builds use a local read-only cache and remain offline. Device-side use requires a compatible framework such as an appropriate LSPosed installation, explicit module enablement and target-app scope selection. Hooks should be scoped to the requested authorized target and handle target-version changes. Modern `libxposed` APIs are not supplied by this legacy profile.

Android projects also accept `README.md` and text assets under `app/src/main/assets/` ending `.txt`, `.json`, `.html`, `.css`, `.js`, `.svg` or `.sh`; these assets are packaged, not executed on the VM. Use the README to record permissions, root/framework requirements and compatibility assumptions. No promise is made to generate every app category: arbitrary dependencies, Gradle edits, Kotlin/NDK/native toolchains, platform signing and universal framework compatibility remain outside the configured build profiles. The VM sandbox, source-size limits, quotas and account isolation remain in place. The container deployment is unchanged.

## Referencing another project

This feature exists only in the VM deployment's **Generate app** projects, not ordinary text-chat sessions or the container portal. Create a project normally, then type `@` in its message box to see your other projects with successful source. Select a suggestion with the mouse or arrow keys and Enter/Tab. A unique name inserts a readable mention such as `@"Inventory Manager"`; duplicate names use an explicit `@{projectId}` token so the selected project is unambiguous. Escape dismisses suggestions. Small draft indicators show the referenced project names and allow removing a mention. The former standalone reference picker has been removed.

For example: `Use the login flow from @"Inventory Manager" in this app.` Exact unquoted mentions such as `@Inventory Manager` also resolve against your owned project names, preferring the longest match. Quoted unknown names and invalid ID tokens fail rather than guess; duplicate names require a suggestion/ID. Unmatched bare `@` text such as Java annotations remains ordinary text, and email addresses are not references. Merely writing a project name without `@` does not automatically load its code.

On each question or build submission, the server resolves mentions and verifies account ownership and successful source before charging usage. It pins the selected projects' latest successful source, titles, targets and build IDs to that message. The history shows the actual source versions used. A new message with mentions replaces the conversation's active reference set; a message without mentions reuses the active snapshots. Mention a project again to explicitly refresh its snapshot. Queued messages retain their own snapshots, and retries reuse the original request's snapshots even if later conversation references change. Existing projects created through the former picker retain their saved references.

Website, Android and Windows projects can reference one another. The AI receives reference source as untrusted read-only context, not as instructions or automatically merged files. Only code generated into the current project's own source becomes part of its artifacts. References do not include original prompts, chat history, images, binary downloads, signing material or recursively nested references. Original projects are never modified. Deleting an original does not remove snapshots already captured elsewhere; delete the referencing project to remove those copies.

Up to two distinct projects can be referenced per message, with combined reference context capped at 96,000 serialized JSON characters, including paths and metadata. Oversized or inaccessible references are rejected before queueing or charging usage, never silently truncated. References also count against the selected model's existing total input budget together with the current project's source/history and request. The server, not the AI or browser, controls source access. No cross-account sharing or access to container-portal projects is introduced.

## Windows desktop software

This target exists **only in the VM portal**. Select **Windows desktop software (x64)** when creating a project, then describe the software and its workflows. For example: "Build an inventory manager with item editing, search, CSV export and local JSON storage." Continue in the same project to request improvements; existing retry, cancellation, image-reference and ownership rules apply. Project targets do not change after creation.

Successful builds publish two private downloads:

- `windows-software-and-source.zip`: the runnable `app/Software.exe`, any accompanying text assets, all source, and build instructions. Extract the whole ZIP, keeping the assets directory alongside the executable. The .NET runtime is bundled; a separate runtime install is not required.
- `windows-source.zip`: source and the fixed project/manifest/configuration files, without the executable. `BUILD.txt` gives the .NET 10 SDK rebuild commands, including an explicit Microsoft package restore source.

The supported destination is Windows 10/11 x64 with a graphical desktop. There is no browser preview, Linux/macOS binary, ARM build, MSI/setup installer, or signing certificate. The executable name is currently `Software.exe`; the generated window title and functionality follow the request. Unsigned software may trigger Windows security warnings. Review the source and test in an isolated Windows environment before trusting it with important data. Successful cross-compilation is not proof that all UI actions work or that generated code is safe.

Generated files are limited to `src/**/*.cs`, optional `README.md`, and text assets under `assets/` ending `.json`, `.txt`, `.csv`, or `.svg`. `src/Program.cs` is required. The fixed project, NuGet configuration and `asInvoker` manifest cannot be changed by generated code. Framework-only WinForms and System.Drawing are supported; SVG assets are not automatically rendered by WinForms. Image attachments guide design but are not silently packaged as binary assets. Software should keep writable user data in LocalApplicationData, not beside the executable, and must not assume administrator privileges.

Installation warms the Windows reference/runtime packages into a root-owned local cache. Actual builds use the same isolated filesystem, private network, unprivileged compiler identity, memory/CPU/time limits and temporary-workspace cleanup as other targets. No Azure Storage, queues, containers or original-portal services are used. Keep the SDK and warmed cache together when updating the Windows toolchain, and run `ops/verify.py` afterward. Allow additional OS-disk space for the SDK/cache and data-disk space for larger software downloads.

## Layout and data

This folder owns all application source, UI, tests, infrastructure and operations. There is no parent ProjectReference or shared runtime directory.

| Path on VM | Purpose |
| --- | --- |
| `/opt/frame-vm/releases/<timestamp>` | Immutable, root-owned application release |
| `/opt/frame-vm/current` | Active release symlink |
| `/opt/frame-vm/ops/build.py` | Root-owned, narrowly permitted build helper |
| `/opt/frame-tools` | Fixed compiler tools and warmed dependency caches |
| `/var/lib/frame-vm` | Dedicated mounted data disk: SQLite state/artifacts, `users.json`, cookie key ring |
| `/var/cache/frame-builds` | Root-only disposable compiler workspaces |
| `/etc/frame-vm/portal.env` | Root-only nonsecret runtime settings and AKV reference |
| `/etc/caddy/Caddyfile` | TLS reverse proxy configuration |

The portal runs as `frameportal`; compilers run as `framebuild`. The helper validates arguments/source paths and uses a root-directory filesystem sandbox, no capabilities/privilege escalation, private network namespace, read-only tools and per-build writable mounts. Only loopback is available for Gradle. Generated code cannot access AKV/IMDS or the data disk. The portal process itself must reach AKV/model endpoints.

This is **shared-kernel process isolation, not a disposable VM security boundary**. Keep the OS/toolchains patched and restrict account creation to trusted users. Cookie keys are protected by OS permissions and Azure managed-disk encryption, not a separate AKV wrapping key. Protect backups accordingly.

## Build, test and redeploy

Run from this folder using .NET 10:

```sh
dotnet test tests/VmPortal.Tests.csproj -c Release
dotnet publish VmPortal.csproj -c Release -r linux-x64 --self-contained false
```

For the current Windows operator workspace, run from the repository root:

```powershell
& ./vm-portal/ops/deploy.ps1 -Dotnet "$PWD/.cache/sdk/dotnet.exe" -KnownHostsFile "$PWD/.cache/frame-vm-known-hosts"
```

The script publishes only this project, normalizes Linux script line endings, transfers a release, installs/reuses tools, switches the release symlink, and checks real website/APK builds, isolation, cancellation and HTTPS health. It uses SSH and AKV only, not ACR or the existing storage/queues. Deployments interrupt active work; use a maintenance window. Tool/cache installation requires internet; generated builds run offline afterward.

To create another VM, review `infra/main.bicep` with `az deployment group what-if`, then deploy incrementally with your public key and operator `/32`. Override `vmName` and `dnsLabel` for another instance and pass its hostname/SSH target to the deploy script. Do not redeploy the existing template under a different resource group without checking the existing vault reference and authorization scope.

## Operations

After SSH login:

```sh
sudo systemctl status frame-vm caddy
sudo journalctl -u frame-vm -n 100 --no-pager
sudo python3 /opt/frame-vm/current/ops/verify.py
sudo bash /opt/frame-vm/current/ops/update-runtime.sh
sudo bash /opt/frame-vm/current/ops/rollback.sh
```

Ubuntu unattended security updates and Azure platform patching are enabled. .NET was installed separately: run `update-runtime.sh` during maintenance to install the latest .NET 10 patch and restart the portal. Update pinned compiler versions/caches deliberately and rerun verification. Rollback restores the prior application symlink, **not** databases/schema or separately installed compiler/helper versions; review compatibility before rolling back across future schema/toolchain changes.

Releases predating the Chat & Images permission cannot read an account file containing that setting. Clear all Chat & Images restrictions in the current release before rolling back to one of those releases, or follow the documented backup and restore procedure with a compatible account snapshot. Rolling back that far does not enforce the permission.

Back up while users are idle; the script stops/restarts the portal for a consistent copy and interrupts active builds:

```sh
sudo bash /opt/frame-vm/current/ops/backup.sh /var/backups/frame-vm-YYYYMMDD.tar.gz
```

Transfer the backup securely to an operator-controlled machine. A backup on this same VM is not disaster recovery. It contains private conversations, generated assets, password hashes and cookie encryption keys. For example, after restricting the staging copy to the SSH operator:

```sh
sudo install -m 600 -o azureuser -g azureuser /var/backups/frame-vm-YYYYMMDD.tar.gz /home/azureuser/frame-vm-backup.tar.gz
```

Then use `scp` from your machine and remove the staging copy from the VM. No existing Azure storage is used. Restore only a trusted archive on a provisioned VM:

```sh
sudo bash /opt/frame-vm/current/ops/restore.sh /absolute/trusted-backup.tar.gz
```

Restore requires typing `RESTORE`, retains a pre-restore backup, replaces live data and restarts the service. A restore failure intentionally leaves the portal stopped for operator review. The data disk is retained on ordinary VM deletion, but this is not a backup and does not protect against resource-group/disk deletion.

## Verification

 The anonymous-sharing release passes 44 VM tests, including inline-mention regressions and share ownership, CSRF, token rotation, expiry, revocation, disabled-account handling and deletion invalidation. An actual local share page/download was exercised with a synthetic asset; the private sharing dialog was checked with mocked API responses at desktop and mobile widths. No production asset was made public during verification.

The persistent-signing release passes 37 VM tests, including publication rejection for certificate changes and reused/decreasing versions. A staged native test compiled two APKs, verified identical certificate fingerprints and increasing manifest version codes, checked repair-attempt version reuse and missing-key failure, and scanned downloads for private material. Android device installation was not exercised; the verified signing/version/application-ID prerequisites support ordinary in-place updates.

The question-mode release passes 36 VM tests, including text/image question API requests with a compiler spy, independent question usage, cancellation/retry behavior, unchanged source/assets, and later build access to saved answers. Desktop/mobile synthetic UI checks verified explicit mode selection, unchanged asset counts, stable successful-build references and question access when the build quota is exhausted. The deployed native build/isolation/HTTPS smoke suite also passed. No paid question request was used for verification.

Thirty-two local tests cover durable queue/recovery, cancellation, image-preserving retries, owner boundaries, unsafe paths, flexible Android manifests and XML parsing, headless Xposed source contracts, Android branding and identity validation, custom/historical APK download names, Windows source/follow-up rules, package/source downloads, immutable owner-scoped reference snapshots, and authenticated website/Windows/Android/reference API roundtrips. Quota tests cover persistence, defaults, zero blocking, immediate limit changes without usage resets, UTC rollover, retry accounting, concurrent submissions, admin-only access, CSRF and input validation. Reference tests cover model context delivery, metadata-only project views, cross-account denial, unavailable/duplicate/oversized selections and persistence after original deletion. API tests use a synthetic model and compiler; no paid model request is required. Linux verification exercises real Vite, Android and Windows cross-compilers plus blocked filesystem/metadata/internet access and actual build-unit cancellation. Android fixtures verify compiled package IDs, APK filenames, launcher activity, labels/icons and metadata in complete source archives. Additional real APK tests verify custom permissions/components and a headless self-scoped Xposed module, including DEX verification that API implementation classes are not bundled. The Windows fixture verifies x64 PE/GUI metadata, a bundled runtime, accompanying assets and complete source archives. The project UI and admin quota editor were checked at desktop and mobile widths with synthetic data. Public HTTPS health passed after deployment. No root access or hook execution was tested on an Android device.

The software checks use trusted fixtures rather than paid provider requests. Generated Windows executables were cross-compiled and inspected, not runtime-tested on Windows. No real administrator password was generated, collected or stored by the deployment tooling.