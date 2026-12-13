# Architecture decision 002 — Isolated Identity persistence

Status: Accepted by owner and engineering for Mission 015, 2026-11-26.

## Decision

Use Microsoft's ASP.NET Core Identity Entity Framework Core store exclusively for account persistence. The dedicated `IdentityContext`, user model and framework configuration reside in Web and map only the `identity` schema. Identity managers remain the account API. This adopts Entity Framework only for the Identity model.

The supported store avoids maintaining security-sensitive custom Dapper implementations of concurrency, password/security stamps, lockout, roles, authenticator material, recovery codes and tokens. This persistence approach is appropriate beyond a demonstration and can support commercial scale with normal capacity testing, indexing and operational controls. Identity's store contracts retain a replacement boundary if a separately reviewed need justifies another provider.

Core and Application have no Identity/EF dependency. Financial persistence remains Dapper plus SQL-owned, short atomic transactions. No financial entity is mapped into IdentityContext. Web serves bundled fictional CAMT.053 downloads. Financial statement persistence and artifact delivery belong to the guarded CLI workflow.

## Schema and deployment

Reviewed SQL, versioned by the existing TEST and curated deployment streams, is the only migration authority. EF generates the initial model description offline. The reviewed SQL is an immutable embedded migration. There are no runtime EF migrations, EnsureCreated calls, EF migration journal or startup schema changes.

The restricted Identity SQL principal has the necessary account DML, fixed-role reads, metadata visibility within its schema, procedure-only audit appends/administration locking, and read-only release compatibility metadata. It has no financial access, SQL role administration or DDL. Operator account roles do not change SQL principal membership.

Account administration has one EF transaction owner, including Dapper calls to the SQL administration lock and audit append procedure on that same connection/transaction. This exception does not alter financial transaction ownership.

## Consequences and limits

EF packages are pinned and upgraded with SQL/model compatibility validation. Database constraints enforce normalized identity uniqueness and one fixed application role per account. The runtime validates actual target, principal, release, source-defined Identity schema/ACLs and effective privileges before EF queries.

The current restricted Web SQL runtime combines Identity and owner-facing procedures for wallets and opening observations. The [Web guide](../operations/web-development.md#configure-the-guarded-web-host) lists its configuration and guard checks. A shared SQL login relies on the server application to authenticate and supply the actor. Account/server administrators remain trusted, and these controls do not claim protection against a compromised privileged process or database administrator.

Reference: [Microsoft Identity store architecture](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/identity-custom-storage-providers?view=aspnetcore-10.0).
