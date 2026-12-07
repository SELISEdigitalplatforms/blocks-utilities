# Blocks Utilities

Utilities service of the SELISE `<Blocks/>` platform. It bundles the cross-cutting product capabilities that the other Blocks services and consoles rely on:

- **Subscriptions and billing**: plans, prices, discounts and campaigns, usage meters and entitlements, renewals, plan changes, and financial documents
- **Payments**: hosted checkout, payment methods, payment validation, provider webhooks (Adyen, Stripe) and reconciliation
- **Template engine**: reusable server-side templates rendered on demand
- **Magic links**: single-use signed links and short URLs
- **PDF generation**: server-side PDF rendering, stamping, and conversion of word-processing documents to PDF
- **PDF hash signing**: CAdES-BASELINE-T signatures over document hashes under the SELISE certificate authority, for the caller to embed as PAdES — see [docs/pdf-hash-signing](docs/pdf-hash-signing/README.md)
- **Sequences and identifiers**: ordered, unique identifier generation
- **Geolocation**: IP geolocation lookups through a third-party provider
- **Drive**: OneDrive and SharePoint for a connected user — browse, search, create folders, import into Blocks Storage and push Blocks Storage files back out — see [Drive](#drive) below
- **Mail requests**: billing email is composed here and **published to the platform's mail service** for delivery — see [Mail](#mail) below

The repository ships a web console (React) for managing these utilities and an HTTP API plus a background worker (both .NET) that implement them.

## Repository layout

```
server/   .NET backend
  Api/                          ASP.NET Core HTTP API; also serves the built SPA from wwwroot
  Worker/                       background service: queue consumers, payment reconciliation, outbox
  Subscription.DomainService/   subscriptions, plans, discounts, billing, usage and entitlements
  Payment.DomainService/        checkout, payment methods, providers, webhooks, reconciliation
  Utility.DomainService/        magic links, PDF generation, PDF hash signing, template engine, sequences, geolocation
  XUnitTest/                    backend unit tests (xUnit)
  Blocks.slnx                   solution file
client/     web console (React 18, TypeScript, Vite, Tailwind, Radix UI; Vitest for unit tests)
e2e/        end-to-end tests (Playwright), see e2e/README.md
docs/       subscription lifecycle, plan authoring and tracing guides
monitoring/ monitoring assets
scripts/    security scan entry point and the payment key-vault setup scripts
.github/    CI workflows, including the per-environment deploy pipelines
```

The API and Worker are built on the `SeliseBlocks.Genesis.OS` platform package, which provides configuration, secrets resolution, messaging (RabbitMQ or Azure Service Bus), logging and the authentication middleware.

Database routing follows the tenant's stored connection and database name through Genesis 4.2.2. Payment, subscription, PDF, template and sequence records are tenant-owned; repositories resolve the target for each operation. Payment/subscription work queues and the subscription tenant roster (`SubscriptionTenants`) are deliberately kept on the main `BlocksRootDb`, and a queued item carries the tenant ID used by its handler. Magic links remain in the configured root tenant's database, so `RootTenantId` must resolve to the one root tenant on main. Deploy the updated API and Worker together before creating environments on separate connections. This change does not move existing tenant data.

In production the SPA is compiled into `server/Api/wwwroot` and served by the API itself, which substitutes `__BLOCKS_*__` placeholders in `index.html` with runtime values from configuration (see `ApplyFrontendRuntimeSettings` in `server/Api/Program.cs`).

## Mail

This service does not deliver email. It composes a mail request and publishes it to the platform's
mail listener, which owns the templates, the transport and the sending:

- `Subscription.DomainService/Messaging/SendMail.cs` is the wire contract. It is deliberately a copy
  of `DomainService.Dtos.SendMail` in blocks-os rather than a shared dependency, so **property names
  and shapes here must stay compatible with that listener** — changing one side without the other
  stops mail being delivered, silently.
- `SubscriptionFinancialDocumentDeliveryService` publishes invoice and financial-document mail.
- `UsageThresholdEmailService` publishes usage-threshold warnings.
- `MailDeliveryReporter` records the outcome of each publish, including the payload, so a mail that
  never arrives can be traced from this side.

There is therefore no SMTP configuration, no mail template store and no template editor in this
repository. How a message looks, and where it is finally sent, belongs to the mail service.

## Drive

API-only integration with OneDrive and SharePoint through Microsoft Graph, built for the SELISE
Signature app (spec: `docs/specs/004-drive-integration/README.md`; full flow, setup and error reference:
`docs/drive/v1/README.md`). Nothing in the console shows it.

- One platform-owned, **multi-tenant** Entra app registration. Users from any Microsoft
  organization or personal account consent to it with delegated permissions; the backend never
  sees more than the user could open themselves.
- One connection per user per project. `POST api/drive/connections` returns the Entra authorize
  URL (PKCE); Entra calls `GET drive/connections/callback` (outside the `api` prefix, so the Genesis origin check does not block the Entra referer), which stores the refresh token
  encrypted and redirects to the caller's `returnUrl` with `?driveStatus=connected|failed|admin_consent_required`.
  `returnUrl` must be on one of the project's registered domains.
- `GET sites`, `GET items` (browse, search, sort, forward-only `cursor` paging), `POST folders`,
  `POST imports` (drive file into Blocks Storage, returns the new `fileId`), `POST uploads`
  (Blocks Storage files into a drive folder, per-file results, Graph renames on a name clash).
- Organizations that require admin consent get `admin_consent_required`; `GET connections/me`
  carries the admin-consent URL to show an IT admin.
- Graph throttling is retried honoring `Retry-After`, then surfaced as 429 with the same header.

Configuration: the `Drive` section in `appsettings*.json` holds `ClientId` and `RedirectUrl` of
the Entra app, the authority and Graph URLs, scopes, and size and page limits. The two secrets
are not in configuration: every project that uses the drive creates them in its blocks-os console
under fixed names, `drive-client-secret` (the Entra client secret, the same value everywhere) and
`drive-token-encryption-key` (base64 of 32 random bytes, generated per project, the key refresh
tokens are encrypted under). They are found by name in the calling project at runtime and cached
for `SecretCacheSeconds`; no ids are copied anywhere (spec 004, Amendment 1). The
`StorageDirectories` map needs a `Blocks-Utilities-Drive-Imports` entry.

## Prerequisites

- **.NET SDK 10.0** (the projects target `net10.0`; verified with SDK 10.0.302)
- **Node.js and npm** (verified with Node.js 24 and npm 12; the Docker build uses Node 22)
- For e2e: the Playwright Chromium browser (`npx playwright install chromium` inside `e2e/`)

## Setup

```bash
# backend
dotnet restore server/Api/Api.csproj
dotnet restore server/Worker/Worker.csproj

# frontend and e2e (npm ci installs exactly what the lockfile pins)
npm ci --prefix client
npm ci --prefix e2e
```

## Running locally

`run.sh` (Linux/macOS/Git Bash) and `run.ps1` (Windows PowerShell) wrap the common workflows:

```bash
./run.sh -b        # run the API (port 5000)
./run.sh -w        # run the Worker
./run.sh -f        # run the frontend dev server (port 4000)
./run.sh -a        # build the frontend into wwwroot, then run API + Worker
./run.sh -k        # free port 5000
./run.sh -h        # all options, including test shortcuts (-tf, -tb, -te, -ta)
```

**Prerequisite the scripts cannot create for you:** at startup the API and Worker resolve their secrets (database, message bus, vault material) through the Genesis configuration layer and then load additional configuration from a MongoDB `Secrets` collection. Without access to a configured secret store and database the backend will not boot. The frontend dev server runs standalone: copy `client/.env.example` to `client/.env`, fill in the values for your environment, then use `npm --prefix client run local` (plain Vite on localhost) or `./run.sh -f` (`npm run dev`, which binds to the named dev host).

Container images: `Dockerfile` builds the API image (frontend build stage + .NET publish stage), `Dockerfile.worker` builds the Worker image.

## Tests

Backend unit tests (no `.sln` at the repo root, target the test project directly):

```bash
dotnet test server/XUnitTest/XUnitTest.csproj
```

Frontend unit tests:

```bash
npm --prefix client run test
```

End-to-end tests (Playwright). These need a reachable instance of the app and a test account; configure `e2e/.env.e2e` first (copy `e2e/.env.e2e.example`). Details, target modes and troubleshooting are in [e2e/README.md](e2e/README.md):

```bash
npm --prefix e2e run test
```

Coverage, when you need numbers rather than pass/fail:

```bash
dotnet test server/XUnitTest/XUnitTest.csproj --collect:"XPlat Code Coverage"
npm --prefix client run test:coverage
```

## Scanning and deployment

- `scripts/scan.sh` is the repository's security scan entry point (SAST, SCA and secret scanning). It is intentionally not tracked in git (it is listed in `.gitignore`); internal environments provide it.
- `scripts/payment-key-vault/` contains the one-time setup scripts for the payment provider token encryption key ring.
- `scripts/junit-to-sonar.py` and `scripts/th-transform.py` convert test and scan output for the reporting pipelines.

Deployment is driven by the workflows in `.github/workflows/`, not by a script in this repository: `ci-dev.yml`, `ci-stg.yml`, `ci_prod.yml` and `cicd-inception.yml` build and deploy per environment, alongside the security gates (`inception-sast.yml`, `inception-sca.yml`, `inception-secrets.yml`, `inception-dast.yml`) and repo hygiene checks.

## Configuration

No secret values belong in this repository. The variables below are names only; set the values in your own environment.

**Backend** (`server/Api/appsettings*.json`, `server/Worker/appsettings*.json`, plus the vault and the MongoDB-backed `Secrets` document): logging levels, `GeolocationApiUrl`, `GeolocationApiKeySecretStoreName`, `GeolocationApiKeySecretName`, `GeolocationCacheSeconds`, `GeolocationProviderDelayMilliseconds`, `RootTenantId`, `ShortUrlBaseAddress`, `PdfToolPath`, `SnsConfigurationName`, and the `Payment` section (rate limits, lock and lease durations, webhook size and timeout budgets, currency minor units; the Worker adds outbox, webhook batch and reconciliation settings). The `Drive` section and its two Blocks Secrets ids are described under [Drive](#drive).

**Frontend** (`client/.env`, template in `client/.env.example`): `BLOCKS_API_BASE_URL`, `BLOCKS_X_BLOCKS_KEY`, `BLOCKS_GOOGLE_SITE_KEY`, `BLOCKS_CONSTRUCT_URL`, `BLOCKS_IDP_BASE_URL`, `BLOCKS_OIDC_CLIENT_ID`.

**E2E** (`e2e/.env.e2e`, template in `e2e/.env.e2e.example`): `E2E_BASE_URL`, `E2E_USERNAME`, `E2E_PASSWORD` and optional knobs documented in [e2e/README.md](e2e/README.md).

## Contributing and security

- Contribution workflow, branch model and review expectations: [CONTRIBUTING.md](CONTRIBUTING.md)
- Reporting a vulnerability: [SECURITY.md](SECURITY.md)
- Community standards: [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md)

## License

[MIT](LICENSE)
