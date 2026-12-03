# PDF hash signing: operations

Spec: [011-pdf-hash-signing](../specs/011-pdf-hash-signing/README.md). This page is the runbook:
what to configure, how to provision the SELISE chain, and what the module does at run time.

## What it does

A caller prepares a PDF, hashes its signature byte range with SHA-256, and posts the hash. The
Worker signs it under a certificate issued to the signer by the SELISE intermediate, adds an
RFC 3161 timestamp, and the caller embeds the returned CMS as a PAdES-BASELINE-T signature. The
file never reaches blocks-utilities.

| Endpoint | Purpose |
|---|---|
| `POST /pdf-hash-signatures` | Queue one signer's hashes (1 to 50). Answers `202` with a `runId`. |
| `POST /pdf-hash-signatures/status` | Poll up to 50 request ids. Signatures appear once `Completed`. |

Both need a bearer token; the tenant comes from it. The signer email must be the token's own email, so the caller signs as itself and a client-credentials token cannot sign. A request re-sent with the same `requestId`
replaces the earlier job and only the later run's outcome is kept.

## Configuration

Section `PdfHashSigning`, read by the Worker only (`server/Worker/appsettings.json` holds the
platform defaults). The Api records and queues; it never touches key material.

| Key | Default | Meaning |
|---|---|---|
| `Chain:CaCertificateName` | `pdfsign-ca-cert` | Key Vault secret holding the root certificate |
| `Chain:IntermediateCertificateName` | `pdfsign-int-cert` | Secret holding the intermediate certificate |
| `Chain:IntermediatePrivateKeyName` | `pdfsign-int-key` | Secret holding the intermediate private key |
| `Tenants:<tenantId>:…` | none | The same three names for one tenant, overriding the platform chain |
| `TimestampAuthorityUrl` | `https://rfc3161.ai.moda` | RFC 3161 authority. Public and free; see the spec's deferred decision |
| `SignerCertificateValidityYears` | 3 | Validity of an issued signer certificate |
| `SignerReissueWindowDays` | 30 | A signer certificate this close to expiry is re-issued before use |
| `SignerCacheMinutes` | 15 | Sliding in-memory cache of loaded signers per Worker instance |
| `SignerCacheMaxEntries` | 1000 | Cache bound |
| `WorkerConcurrency` | 8 | Jobs one Worker instance signs at once |
| `WorkerRetryCount` | 3 | Retries for Key Vault Unavailable and TSA failures |
| `WorkerRetryBackoffSeconds` | 2 | First retry wait; doubles each time |

Key Vault itself is reached the way the payment key ring reaches it: the environment variable
`KeyVault__KeyVaultUrl` names the vault and `DefaultAzureCredential` authenticates, so on the
cluster the pod's managed identity is used and no client secret exists anywhere. The identity
needs **get** and **set** on secrets. With the variable unset, or a non-Azure vault type, the
gateway reports Unavailable and every signing job fails with
`pdf_hash_signing_key_vault_unavailable`.

## Provisioning the chain

The module issues signer certificates but never the root or the intermediate. Those are created
once, by hand, by whoever holds the CA role, and stored as three secrets. Nothing in the
repository or the cluster ever sees the root private key.

Secret value formats, as `SecretCodec` reads them:

- certificates: base64 DER, or PEM;
- the intermediate key: PKCS#8 PEM (`-----BEGIN PRIVATE KEY-----`), or PEM RSA key, or the
  legacy TSP form (base64 of a PEM key pair).

Generate, on an offline machine:

```bash
# Root: 4096-bit, 20 years, CA:TRUE, keyCertSign+cRLSign. Keep root.key offline.
openssl req -x509 -newkey rsa:4096 -sha256 -days 7300 -nodes \
  -subj "/CN=SELISE Root CA/O=SELISE" \
  -addext "basicConstraints=critical,CA:TRUE" \
  -addext "keyUsage=critical,keyCertSign,cRLSign" \
  -keyout root.key -out root.crt

# Intermediate: 3072-bit, 10 years, pathlen:0.
openssl req -newkey rsa:3072 -sha256 -nodes \
  -subj "/CN=SELISE Issuing CA/O=SELISE" \
  -keyout int.key -out int.csr
openssl x509 -req -in int.csr -CA root.crt -CAkey root.key -CAcreateserial -days 3650 -sha256 \
  -extfile <(printf "basicConstraints=critical,CA:TRUE,pathlen:0\nkeyUsage=critical,keyCertSign,cRLSign\nsubjectKeyIdentifier=hash\nauthorityKeyIdentifier=keyid") \
  -out int.crt
openssl pkcs8 -topk8 -nocrypt -in int.key -out int.pk8.pem
```

Store, with the secret names from configuration:

```bash
VAULT=blocks-keyvault-dev
az keyvault secret set --vault-name "$VAULT" --name pdfsign-ca-cert  --content-type application/pkix-cert --value "$(openssl x509 -in root.crt -outform DER | base64 -w0)"
az keyvault secret set --vault-name "$VAULT" --name pdfsign-int-cert --content-type application/pkix-cert --value "$(openssl x509 -in int.crt  -outform DER | base64 -w0)"
az keyvault secret set --vault-name "$VAULT" --name pdfsign-int-key  --content-type application/x-pem-file --file int.pk8.pem
shred -u int.key int.pk8.pem int.csr   # the intermediate key now lives only in Key Vault
```

Then restart the Worker, or wait: the chain is read on the first signing job and cached for the
life of the process, and a Missing or Unavailable chain is never cached.

Give the Signature app, or any validator, `root.crt` as an extra trust anchor. The EU DSS
validator in this repository takes it through `PdfSignatureValidator:ExtraAnchorsPath`.

Rotating the intermediate: issue a new one under the same root, write the two secrets as new
versions, restart the Worker. Signer certificates issued under the old intermediate stay valid
until they expire; signers are re-issued under the new one only when their own certificate nears
expiry. To force immediate re-issue, change the secret names in configuration instead, which
makes every signer look new.

## Signer secrets

Per tenant and signer, two secrets, written by the Worker on first use:

| Secret | Content |
|---|---|
| `pdfsign-<tenant>-<sha256(email)[0..16]>-cert` | Signer certificate, base64 DER |
| `pdfsign-<tenant>-<sha256(email)[0..16]>-key` | Signer private key, PKCS#8 PEM |

The email is lower-cased and trimmed before hashing, so no personal data sits in a secret name
and two tenants never collide. Re-issue writes new versions; nothing is ever deleted.

## Run-time behaviour and codes

- Jobs live in `PdfHashSigningJobs` in the tenant database and expire **30 days** after
  completion through a TTL index on `CompletedDate`. A job still queued or running never expires.
- Audit rows live in `PdfHashSignatureRecords`, forever, with the SHA-256 of the CMS rather than
  the CMS itself.
- A request is all or nothing: any document failing fails the job and records nothing.
- With `messageCoRelationId`, one notification `PdfHashSigningCompleted` is sent with the outcome
  only; signatures are read from the status endpoint.

| Code | Where | Meaning |
|---|---|---|
| `pdf_hash_signing_invalid_hash` | accept, 400 | A hash is not base64 of 32 bytes |
| `pdf_hash_signing_duplicate_document` | accept, 400 | A document id repeats |
| `pdf_hash_signing_invalid_signer` | accept, 400 | Signer email or name unusable |
| `pdf_hash_signing_documents_required`, `_too_many_documents`, `_request_id_required` | accept, 400 | Shape errors |
| `pdf_hash_signing_queue_unavailable` | accept, 503 | Job could not be stored or published |
| `pdf_hash_signing_not_found` | status | Unknown to this tenant, or expired |
| `pdf_hash_signing_key_vault_unavailable` | job Failed | Key Vault unreachable after retries |
| `pdf_hash_signing_chain_missing` | job Failed | A chain secret missing or unparsable, or the intermediate outside its validity |
| `pdf_hash_signing_timestamp_unavailable` | job Failed | TSA unreachable, refused, or returned a token that does not validate, after retries |
| `pdf_hash_signing_error` | job Failed | Anything else; see the Worker log |

## Checking a signature

Embed the returned CMS in the prepared PDF and run the file through
`POST /pdf-signature-validations` with the SELISE root as an extra anchor. The expected verdict
is `PAdES-BASELINE-T` with every signature `TOTAL_PASSED`. This is the spec's AC-6 and is a
manual check on dev before the Signature app switches over.
