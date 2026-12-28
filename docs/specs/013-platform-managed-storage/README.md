# Spec 013: Platform-managed storage configuration

**Status:** Superseded by StorageDriver.OS 4.2.1 (2026-12-24); decorator removed
**Date:** 2026-12-23

Incident: invoice PDFs of project SELISE AMLC fail on prod since 2026-12-19 with
`ArgumentNullException: connectionString` out of the storage driver. Five FinancialDocumentDelivery
work items are dead-lettered.

## Outcome

`SeliseBlocks.StorageDriver.OS` 4.2.1 was published on 2026-12-23 at 16:40 UTC, a few hours after the
decorator below was written. It is built from blocks-os main and carries the platform-managed branch
itself (`IsPlatformManaged`, `IPlatformStorageSource`, root-tenant secret read with the forced context).
Utilities now pins 4.2.1 and the decorator, its row reader and tests are deleted. The driver registers
`IPlatformStorageSource` itself and reads `RootTenantId` from configuration, which both hosts carry.
The decorator shipped to dev, stg and main (#934, #935, #936) and was removed by the follow-up PR.
The rest of this spec records the interim fix and the incident.

## Problem

Blocks OS hotfix PR #474 (merged 2026-12-19) moved the platform's default storage credential out of
every project tenant and into the root tenant. A project's `storage-config:<Name>` row is now marked
`IsPlatformManaged` and carries **no secret ids**; Blocks OS resolves such a row against the root
tenant's row of the same name (provider and secrets in the root tenant, expiry and size settings from
the project). A cleanup run named `platform-credentials-cleanup` applied this to existing projects on
2026-12-19 16:23 UTC.

Utilities embeds `SeliseBlocks.StorageDriver.OS` 4.2.0, the newest version on NuGet. Its
configuration provider reads the project row, finds no secret id for the connection string, skips the
field without a warning and hands Azure a null connection string. The version with the platform-managed
branch (5.0.0) lives inside the blocks-os solution and is not published.

## Decision

Resolve platform-managed rows inside Utilities, in front of the driver, so Utilities does not wait for
a driver release:

- A decorator over the driver's `IStorageConfigurationProvider`. When the driver returns a configuration
  with **no credential at all** (none of connection string, secret key, access key, password, SFTP key)
  **and** the project's raw row carries `IsPlatformManaged: true`, the row is resolved against the root
  tenant's row of the same name. The driver's `StorageSettings` predates the flag, so the flag is read from
  the raw row in the tenant's `KeyValueStores` collection. A credential-less row without the mark is broken,
  not shared: it yields no configuration, so no tenant can borrow the platform credential by writing a bare
  row with a matching name.
- The root row is read from `KeyValueStores` in the root database (`IBlocksSecret.DatabaseConnectionString`,
  `RootDatabaseName`), the root tenant id from configuration key `RootTenantId`, which both hosts carry.
- Root secrets are read through the driver's `IStorageSecretAccessor` with the root tenant context forced
  (`BlocksContext.SetContext(..., changeContext: true)`), because under an API request the ambient
  authenticated caller wins over `ExecuteInContext` and the read would land in the project tenant.
- Project-level settings are kept: ItemId, Name, upload and download URL expiry, maximum file size,
  upload verification set, dates, owners, organization.
- A missing mark, a missing root tenant id, a missing root row, or a root row that is itself
  credential-less logs one error (`[storage-config] platform-row-unusable`) and yields no configuration,
  the same as the driver does for an unusable secret.
- As in Blocks OS, any root row of the same name can be borrowed; there is no separate allowlist of
  shareable names. The root tenant is platform-operated, and its rows exist to be shared this way.

## Out of scope

- `GetByStrategyAsync` and `GetAllAsync`: delegated to the driver unchanged; Utilities reads storage
  configuration by name only.
- Writing or migrating rows. Utilities only reads.
- Removing the decorator once StorageDriver.OS 5.0.0 is published: a follow-up, bump the package and
  delete `Utility.DomainService/Storage/PlatformManaged*` and `PlatformStorageRows`.

## Verification

- Unit tests in `XUnitTest/Storage/PlatformManagedStorageConfigurationProviderTests.cs`.
- On dev: the worker logs `SavePdfToStorage: Successfully saved PDF` for a financial document of a
  project whose storage row is platform-managed, then requeue the prod dead letters via
  `POST /subscription-background-work/dead-letters/{workItemId}/requeue`.
