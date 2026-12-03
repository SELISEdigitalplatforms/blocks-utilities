# Spec 011: PDF hash signing (SELISE CA)

**Status:** Approved (2026-12-01)
**Date:** 2026-12-01

Origin: port of the standalone TSP service (`l3-net-tsp-signature`, branch `dev-hostup`) into blocks-utilities.

## Problem

The SELISE advanced electronic signature is produced today by a separate .NET 6 service. It keeps a
SELISE root and intermediate certificate in Azure Key Vault, issues a certificate per signer under
that chain, and signs the hash a caller sends. It is out of support (net6.0), has no tests, builds on
iText 7 under AGPL, ships its Key Vault client secret in `appsettings`, and runs its own web API and
worker outside the platform.

Who hurts: the Signature app, whose only in-house signing back end is that service; the platform
team, who maintain a one-off deployment for one capability; and anyone auditing the licence and
secret handling.

blocks-utilities already owns the rest of the PDF utilities (generation, ingestion, signature
validation) and already has a Key Vault gateway. The signing capability belongs beside them.

## Scope

### In

- One endpoint that signs **one or more document hashes** for a named signer and returns a
  **detached CAdES signature** per hash, suitable for embedding in a PDF as PAdES by the caller.
- **SELISE as certificate authority.** Root and intermediate certificates and the intermediate
  private key live in Key Vault under configured names. A **signer certificate** is issued under the
  intermediate on first use and reused afterwards, as the TSP does.
- A **timestamp** from the configured RFC 3161 authority on every signature.
- An **audit record** per signed hash: signer, chain, serial, time, hashes.
- Tenant isolation: certificates, audit records and configuration are resolved per tenant.
- Unit tests for the CMS builder and the certificate issuer against a test chain.

### Out

- OTP or any second factor before signing (dropped, 2026-12-01).
- Organization certificates (`SignOrgCert` in the TSP). Signers are people.
- Signing whole files from storage; placing the signature into the PDF; `/DSS` or LTV augmentation.
- Issuing or rotating the root and intermediate (a setup script, as `scripts/payment-key-vault` is).
- Qualified signatures, RVL or any external trust service provider.
- A console UI.
- Revocation (CRL/OCSP) for issued signer certificates.
- The TSP's legacy `Sign` / `VerifyAndSign` / `DigitalSign` routes and its webhook callback.

## Domain Model

- **Chain.** One platform chain: three Key Vault secrets whose names come from platform
  configuration, `CaCertificateName`, `IntermediateCertificateName`,
  `IntermediatePrivateKeyName`. A tenant may override the three names in its own configuration
  to use its own intermediate; nothing else differs per tenant. Read through a Key Vault gateway
  with the Found / NotFound / Unavailable outcomes `IKeyVaultSecretGateway` has today. Cached in
  memory for the process lifetime once found; a NotFound or Unavailable chain fails the request
  and is not cached.
- **SignerCertificate.** One RSA 2048 key pair and one X.509 certificate per signer per tenant,
  subject `CN=<signer display name>, E=<signer email>`, issued by the intermediate, SHA-256, valid
  **three years** from issue. Stored as two Key Vault secrets, PKCS#12 (certificate) and PEM (key),
  under a name derived from **tenant id plus a hash of the normalised email**, never the raw email
  local part the TSP uses. Issue happens on first signature and is **create-only**: an existing
  secret is never overwritten. An expired certificate is re-issued under a new secret version.
  Identity is the email: a later request naming the same email with a different name keeps the
  existing certificate, and the current name is picked up only at expiry re-issue.
- **Signer cache.** The worker keeps loaded signer certificates and keys in a bounded in-memory
  cache (per tenant and signer, 15 minutes sliding, at most 1,000 entries, least recently used
  evicted). An expiry re-issue clears the entry. Keys never leave process memory and are never
  logged.
- **Signature.** A detached CMS `SignedData` over the caller's hash: digest SHA-256, RSA PKCS#1
  v1.5, signed attributes `content-type`, `message-digest`, `signing-time`,
  `ESS signing-certificate-v2`; the full chain (signer, intermediate, root) in `certificates`; a
  timestamp token from the TSA as the unsigned `signature-time-stamp` attribute. That is
  **CAdES-BASELINE-T**, which the caller embeds to obtain PAdES-BASELINE-T. (The TSP labels its
  output PAdES-BASELINE-B while also attaching the timestamp; this spec names it correctly.)
- **PdfHashSignatureRecord** (Mongo, tenant-owned, one per signed hash, kept forever): `Id`,
  `TenantId`, `RequestId` (caller's), `RunId`, `DocumentId` (caller's), `SignerEmail`,
  `DocumentHash`, `SignatureSha256` (hash of the CMS, not the CMS), `SignedAtUtc`,
  `CertificateSerial`, `CertificateSubject`, `CertificateIssuer`, `ChainSubjects`,
  `SignatureLevel` ("CAdES-BASELINE-T"), `CreatedBy`, `CreateDate`. Written after the TSA call
  succeeds. Replaces the TSP's `AuditDocument` on `SigningRequest`. The CMS blob itself lives on
  the job only, so it can be read from the status endpoint during the job's 30-day life; after
  that the record proves what was signed and the PDF holds the signature.
- **PdfHashSigningJob** (Mongo, tenant-owned, one per caller `requestId`). Mirrors
  `PdfSignatureValidationJob`: written `Queued` when the request is accepted, moved by the worker
  to `Processing`, then `Completed` or `Failed`, reusing `PdfIngestionStatus`. Carries `RunId`,
  `MessageCoRelationId`, `TenantId`, `UserId`, the signer, the documents to sign, `ErrorCode`,
  `ErrorMessage`, `RequestedAtUtc`, `CompletedAtUtc`. **Re-sending a `requestId` replaces its
  job** under a new `RunId`; every worker write is conditional on the `RunId` still matching, so a
  superseded run is discarded and never notifies. The signature records above are written only by
  the run that wins. A completed job holds the signer summary and the per-document results
  (including the CMS blobs). **Jobs expire 30 days after completion** through a Mongo TTL index
  on `CompletedAtUtc`; this is new, the validation module keeps its jobs indefinitely.
- **Asynchronous.** The API validates, stores the job and publishes one `SignPdfHashesEvent` per
  request; the Worker consumes it, issues or loads the signer certificate, signs every hash, calls
  the TSA, writes the records and completes the job. Decided 2026-12-01 over a synchronous call.

## API Contract

| Verb | Route | Request | Response |
|---|---|---|---|
| POST | `/pdf-hash-signatures` | `requestId` (string, required), `signerEmail` (required), `signerName` (required), `documents[]` of `{ id, hash }` (1 to 50, `hash` base64 of a 32-byte SHA-256), `messageCoRelationId` (optional) | `202` with `requestId`, `runId`, `status: Queued`, `statusUrl: /pdf-hash-signatures/status`, `messageCoRelationId` |
| POST | `/pdf-hash-signatures/status` | `requestIds[]` (1 to 50; blanks ignored, repeats answered once) | `200` with `results[]` of `{ requestId, found, status, isComplete, errorCode, errorMessage, requestedAtUtc, completedAtUtc, signer { certificateSerial, subject, issuer, validTo }, results[] of { id, signature, signedAtUtc, signatureLevel } }`; `signer` and `results` present only when `Completed` |

The status endpoint is a POST carrying a list, for the reason `/pdf-signature-validations/status`
is. A request not submitted by the caller's tenant answers `found: false`.

When `messageCoRelationId` is supplied, one completion notification is published per request when
the job reaches `Completed` or `Failed`, addressed as the validation module addresses its own.

Rejected at accept time, through the existing `ApiResponse` envelope, nothing queued:

- `400` `pdf_hash_signing_invalid_hash` when any document hash is not base64 or not 32 bytes.
- `400` `pdf_hash_signing_duplicate_document` when `documents[].id` repeats.
- `400` `pdf_hash_signing_invalid_signer` when `signerEmail` is not an email or `signerName` is blank.
- `403` `pdf_hash_signing_signer_mismatch` when `signerEmail` is not the token's email, or the token has none.
- `503` `pdf_hash_signing_queue_unavailable` when the job cannot be stored or published.

Failed in the worker, reported on the job as `Failed` with the code, and through the notification:

- `pdf_hash_signing_key_vault_unavailable` when the chain or signer secrets cannot be read.
- `pdf_hash_signing_chain_missing` when a configured chain secret is NotFound or the intermediate
  is outside its validity.
- `pdf_hash_signing_timestamp_unavailable` when the TSA does not answer or returns an invalid
  token, after the worker's retry policy is exhausted.

Every document in a request is signed with the same signer certificate; a request is all or nothing:
a failure on any document fails the job and no record is written for that run.

## Authorization

`[Authorize]`, tenant from the token, as the other PDF utilities. No new permission. A caller
signs only as itself: `signerEmail` must equal the token's email (trimmed, case-insensitive) or
the request is refused with `403`. A token without an email, such as a client-credentials token,
cannot sign at all, so the Signature app must call with the signer's own token. `CreatedBy` on
the job and records is the token's user id.

## Edge Cases & Failure Modes

- Signer certificate exists but its key secret is missing (TSP's half-written state): treat as
  NotFound and re-issue both under a new version; log at warning.
- Two requests for a new signer at once: both may issue; the create-only write makes the second
  lose, and it re-reads and signs with the winner's certificate.
- Key Vault read says Unavailable: the job fails with the Key Vault code, nothing cached, nothing
  written. Transient Unavailable and TSA errors are retried by the consumer up to three times with
  backoff before the job is failed.
- Intermediate certificate expired or not yet valid: job fails with chain missing; never sign
  under it.
- A `requestId` re-sent while its earlier run is in flight: the earlier run's writes are discarded
  by the `RunId` guard and only the later run notifies.
- Worker crash mid-run: the message is redelivered; the run re-reads the job, sees its `RunId`
  still current, and signs again. Signing is repeatable; the records are keyed by run so no
  duplicates survive.
- Signer certificate within 30 days of expiry: re-issue before signing so no signature carries a
  certificate that expires during the document's expected life. (Trigger value is configuration.)
- Signer cache entry for a certificate that was re-issued by another worker instance: the stale
  entry signs with the older, still-valid certificate until its 15-minute window ends. Accepted;
  both certificates are valid and chain to the same intermediate.
- TSA returns a token whose message imprint does not match: reject as timestamp unavailable.
- Hash of a document already signed by the same signer under a different `requestId`: signed
  again; a new record is written. Idempotency is per `requestId` only.

## Non-Functional Requirements

- Design volume: more than 1,000 requests an hour, bursts of 50 documents per request.
- Accept endpoint P95 under 300 ms. Job completion P95 under 5 s for up to 10 documents with a
  warm signer cache, TSA included.
- Worker consumer concurrency 8 per instance; scale by instances. With the signer cache, Key
  Vault sees at most one read pair per active signer per 15 minutes plus one write per issue.
- No private key material in logs, responses or the audit record.
- Key Vault address and credentials come from the environment, as the payment gateway requires;
  nothing from a committed `appsettings*.json`.
- The TSA URL and the three chain secret names are tenant-level configuration with a platform
  default.

## Integrations

- **Azure Key Vault.** Payment's `IKeyVaultSecretGateway` and `AzureKeyVaultSecretGateway` are
  the model. Payment and Utility do not reference each other, so the build either moves both
  files to a small shared project that Payment and Utility reference, or gives Utility its own
  copy (about 100 lines). Decided at build; the create-only rule and the three-outcome read are
  kept either way. `SeliseBlocks.Secrets.OS`, already referenced by Utility, is checked first in
  case it already covers this.
- **BouncyCastle.Cryptography** (MIT) added to `Directory.Packages.props` for CMS, ESS attributes,
  certificate issuance and the TSA client. No iText 7, no PDFBox.
- **TSA** over HTTP, RFC 3161, from configuration. Platform default is the TSP's current one,
  `https://rfc3161.ai.moda`, a free public service, on every environment. The risk that it
  rate-limits or disappears at the design volume is accepted (decided 2026-12-01): the worker
  retries, then fails the job with the timestamp code, and the caller retries the request.
- **Messaging.** One new event, `SignPdfHashesEvent`, on the platform bus, registered beside
  `ValidatePdfSignaturesEvent` with the same consumer registration and message configuration
  pattern. The completion notification reuses the one the validation module sends and carries
  the outcome only: `requestId`, `status`, `errorCode`. Signatures are read from the status
  endpoint, never from the bus.
- **Signature app** switches its SeliseAdvanced hash-signing call from the TSP's
  `IssueDigitalSignature` to this endpoint; shape change is theirs to spec (their spec 009 lineage).

## Acceptance Criteria

Issuance

- **AC-1** Given a tenant with a valid chain and a signer with no certificate, when a hash is
  signed, then a certificate subject `CN=<name>, E=<email>` issued by the intermediate is created
  in Key Vault with a three-year validity, and the signature carries it.
- **AC-2** Given the same signer signs again, when the second request runs, then no Key Vault
  write happens and the same certificate serial is returned.
- **AC-3** Given a signer certificate expiring within the configured window, when a hash is
  signed, then a new certificate is issued and used, and the old one is left in place.
- **AC-4** Given a signer certificate secret with no matching key secret, when a hash is signed,
  then both are re-issued and a warning is logged.

Signing

- **AC-5** Given a valid 32-byte SHA-256 hash, when signed, then the result is a detached CMS
  `SignedData` whose `message-digest` equals the hash, whose `certificates` hold signer,
  intermediate and root, whose signed attributes include `ESS signing-certificate-v2`, and whose
  unsigned attributes hold one RFC 3161 token over the signature value.
- **AC-6** Given that CMS placed by the caller into a prepared PDF, when the file is run through
  `/pdf-signature-validations` with the SELISE root as an extra trust anchor, then the verdict is
  `PAdES-BASELINE-T` and the signature is intact.
- **AC-7** Given ten hashes in one request, when the job completes, then the status answer holds
  ten results in order and ten audit records exist with the request id.
- **AC-8** Given a hash that is not base64 or not 32 bytes, when the request is sent, then `400`
  with the invalid-hash code, no job is stored and nothing is published.
- **AC-9** Given the TSA is unreachable, when the job runs, then after the retries it is `Failed`
  with the timestamp code, no record exists and the notification carries the failure.
- **AC-10** Given Key Vault reports Unavailable, when the job runs, then it is `Failed` with the
  Key Vault code and the chain cache is not populated.

Job lifecycle

- **AC-13** Given an accepted request, when status is read before the worker runs, then
  `status: Queued`, `isComplete: false`, no signer and no results.
- **AC-14** Given a `requestId` re-sent while its first run is still processing, when both runs
  finish, then the job holds only the second run's outcome, one notification was sent, and the
  first run's discard is logged at information level.
- **AC-15** Given a request with `messageCoRelationId`, when the job completes or fails, then
  exactly one completion notification is published for it, carrying `requestId`, `status` and
  `errorCode` and no signature data.
- **AC-16** Given a status read for a `requestId` submitted by another tenant, when it runs, then
  that entry answers `found: false`.

Isolation and audit

- **AC-11** Given two tenants and the same signer email, when each signs, then each gets its own
  certificate and neither can read the other's records.
- **AC-12** Given a signed request, when its records are read back, then they carry serial,
  subject, issuer, chain subjects, document hash, the SHA-256 of the signature and the time, and
  never a private key or the CMS blob itself.
- **AC-17** Given a completed job older than 30 days, when the TTL index has run, then the job
  and its CMS blobs are gone, the status endpoint answers `found: false`, and the signature
  records remain.
- **AC-18** Given the same signer signs twice within 15 minutes on one worker instance, when
  the second job runs, then no Key Vault read happens for the signer.
- **AC-19** Given a request naming an existing signer email with a different name, when the job
  runs, then the existing certificate is used and no secret is written.

## Deferred Decisions

| Decision | Fallback chosen now | Revisit trigger |
|---|---|---|
| Long-term validation data (CRL/OCSP, archive timestamp) | None, CAdES-T only | A consumer needs PAdES-LT or LTA from SELISE signatures |
| Organization certificates | Out of scope | A product needs seals rather than personal signatures |
| Revocation of a signer certificate | None | A compromised or departed signer must be invalidated |
| Root and intermediate provisioning | Manual, documented alongside the payment Key Vault script | First new tenant onboarding |
| Contracted or SELISE-run TSA for production | Public `rfc3161.ai.moda` everywhere, risk accepted | First job failure attributed to TSA rate limiting, or a compliance request for a named TSA |

## Open Questions

None.

## Testing Decisions

- Build note, 2026-12-02 (step 2): a signer certificate is stored as base64 DER, not PKCS#12,
  since the key is its own PEM secret; reads also accept PEM and the TSP's base64-of-PEM key.
  Key Vault has no create-if-absent write, so two instances issuing the same new signer at once
  may both write; each re-reads afterwards and settles on the version Key Vault holds. The key is
  written before the certificate so a crash between the two reads as "no signer yet". The
  `IKeyVaultSecretGateway` moved from Payment to `Utility.DomainService/Shared/KeyVault` (step 1).
- CMS builder: unit tests against a generated test chain, asserting the attribute set, the chain
  order and the message digest (AC-5). The TSA is a fake returning a pre-built token, plus one
  negative test for an imprint mismatch (AC-9).
- Issuer: unit tests with a fake Key Vault gateway covering first issue, reuse, expiry re-issue
  and the half-written state (AC-1 to AC-4), following `PaymentKeyRingStoreTests`.
- Job repository and `RunId` guard: integration tests against local MongoDB, following the
  validation module's, for supersede and read-back (AC-12, AC-14). Build note, 2026-12-02
  (step 4): the Mongo fixture maps every tenant to one database, so tenant isolation (AC-11,
  AC-16) cannot be shown there; it is Genesis routing each tenant to its own database, as for
  every other PDF utility, and the status service answers `found: false` for an id its tenant's
  database does not hold.
- Consumer: unit test with fakes for notify-once (AC-15) and the retry-then-fail path (AC-9).
- Signer cache: unit tests for hit within the window, eviction at the bound, and clear on
  re-issue (AC-18, AC-19).
- TTL expiry (AC-17) is verified by asserting the index definition, not by waiting.
- Build note, 2026-12-02 (step 7): nothing in this repository sets bus prefetch or concurrency
  and Genesis documents no knob for it, so the limit of 8 is a gate inside the consumer
  (`WorkerConcurrency`), not a bus setting. The job write is the run-guarded one; the audit
  records are inserted after it and carry the `RunId`, so a superseded run writes neither, and a
  record insert that fails after the job is Completed is logged as an audit gap rather than
  undoing a delivered signature. Retries are three with a doubling backoff from two seconds.
- AC-6 is a manual check on dev with a PDF prepared by the Signature app, recorded in the PR.

## Decisions log

- 2026-12-01: SELISE remains the CA; RVL is a separate scope and is not involved.
- 2026-12-01: OTP dropped.
- 2026-12-01: sign hashes, not files; no PDF library needed, BouncyCastle for CMS and TSA.
- 2026-12-01: asynchronous job with status and notification, shaped on `/pdf-signature-validations`
  (a synchronous endpoint was drafted first and withdrawn).
- Round 1: subject is name and email; three-year validity; one platform chain with per-tenant
  override; `requestId` only, no `packageId`.
- Round 2: callers include client-credentials tokens; jobs 30 days, records forever; TSA is the
  TSP's `rfc3161.ai.moda`; design volume above 1,000 requests an hour.
- Round 3: both token kinds accepted without distinction; public TSA risk accepted everywhere;
  bounded 15-minute signer cache in the worker; notification carries outcome only.
- Round 4: records store the signature's SHA-256, not the blob; a name change does not re-issue;
  50 documents per request, consumer concurrency 8.
- Round 5 (2026-12-03): the round 3 "any caller may name any signer" rule is withdrawn after the
  security review. `signerEmail` must be the token's email; tokens without one are refused.
