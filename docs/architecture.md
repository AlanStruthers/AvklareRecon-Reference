# Architecture

Avklare Recon targets .NET 10. Financial rules and evidence contracts are source-independent. The XRPL adapter translates source records into exact movements and balance observations. SQL Server stores durable capture, reconciliations, statements and artifacts.

| Project (prefix `Avklare.Recon.`) | Direct project references | Responsibility |
| --- | --- | --- |
| Core | None | Financial types and exact arithmetic |
| Application | Core | Capture, reconciliation, issuance and artifact workflows |
| Data | Application | Guarded SQL Server persistence |
| Sources.Xrpl | Application | XRPL capture and interpretation, including offline fixtures and bounded Testnet reads |
| Formats | Core | CAMT.053 rendering and schema validation |
| Cli | Application, Data, Formats, Sources.Xrpl | In-memory preview and guarded durable workflows |
| Web | Application, Data, Formats, Sources.Xrpl | Razor walkthrough, Identity accounts, wallet portfolios and opening observations |
| Migrations | Data | Curated release manifests and explicit deployment migrations |
| Opening.Worker | Data, Sources.Xrpl | Guarded opening-observation worker |

The CLI and Web are separate hosts. CLI preview runs in memory. The Web demo uses an embedded plan and serves bundled fictional XRP XML. The durable CLI example uses a synthetic USD fixture and persists eligible statements and their emitted bytes. See [CAMT.053 profiles](camt053-artifacts.md) and [Web setup](operations/web-development.md).

The [Identity decision](decisions/002-isolated-identity-persistence.md) confines Entity Framework to account persistence. The scoped [Web SQL runtime](operations/web-development.md#configure-the-guarded-web-host) supports Identity and owner-facing procedures under a restricted principal.

Assess history coverage and balance agreement independently by account, asset and interval. Retain source provenance and exact monetary quantities, make capture retries idempotent, and re-emit original immutable statement bytes.

