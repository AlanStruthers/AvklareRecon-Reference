# Durable capture and reconciliation

Mission 005 implements the SQL Server persistence boundary. The offline XRPL adapter supplies bounded pages and maps validated records. Application records each page before enumerating its mapped postings, then asks SQL Server to seal the run. Adapter book balances and movements use the same exact units. XRPL native balances use XRP with a drop equal to 0.000001 XRP.

## Schema and identity

| Objects | Keys and relationships |
| --- | --- |
| Network | Surrogate key with a unique source and network pair. |
| Run, Expected | Run GUID, network FK, account and asset keys, inclusive interval, state and diagnostic. Expected IDs are keyed by run and record identity. An independent reference distinguishes an explicitly empty manifest from an absent manifest. |
| Page, PageRecord, Gap | Pages keyed by run and ordinal. Child tables store observed record IDs and known gap intervals. Pages retain the raw transcript, requested and returned markers, and returned bounds. |
| Record, Movement, Member | A record has a surrogate key and a unique network and source record key. Movement keys include record, account, currency, full issuer and component. The movement index clusters by record for posting and replay. Membership has a unique run and record pair and composite FKs requiring the same network. |
| CaptureCheckpoint | One verified run per network, account, asset and requested start, with a monotonic end for that start. |
| BalanceObservation, Reconciliation | Observations contain the exact booked balance, actual source, network, account, currency, full issuer, sequence and evidence key. Reconciliations link the sealed run and optional observations through run-consistent FKs, retain available raw observation transcripts, and store exact results and independent assessments. |
| dbo.AvklareCaptureJournal | DbUp migration journal. |

Account and asset identities are represented directly. Network is inherited from the record or run. A string key consists of its exact UTF-16 code units in little-endian order, followed by byte 01. The terminator prevents SQL binary comparison padding from aliasing keys of different lengths. Case, trailing whitespace, and Unicode code unit distinctions are preserved. Native issuer is the empty binary value. The application rejects keys longer than 128 UTF-16 code units before making a SQL call. Core validates required identity text and movement network relationships. Raw source text is also retained as UTF-16 code units. Record replay compares payload bytes and length, ledger index and both directions of movement-set difference. JSON formatting changes in a raw transaction therefore constitute conflicting posting evidence. XRPL transcript overlap with identical transaction text is safe.

Quantities use invariant plain decimal text from ExactQuantity.ToString. There are 1 to 256 integer digits, up to the Core maximum of 128 fractional places, and at most 386 characters including the optional minus sign and decimal point. SQL's quantity validator checks ASCII digits, the zero and sign rules, decimal placement, precision and size. The movement TVP and reconciliation procedure take unbounded Unicode quantity input so validation precedes conversion to stored ASCII. Core supports arbitrary integer magnitude. The separate 256-digit storage limit bounds row size while preserving the full fractional precision and XRPL-range values. Values or calculated results outside this limit fail before storage. Sources remain responsible for units, interpretation and required precision, and C# owns exact arithmetic.

## Transactions and evidence

Posting takes an update lock on the run and a serializable update lock on the unique source record key or key range. The procedure inserts or verifies the complete record and movement set, then associates it with the run in the same short transaction. On error the transaction rolls back. An identical replay can confirm an already associated record after the run is sealed. A record may have zero movements and still has membership. Mappings must supply the complete record-level set across accounts and assets. Third-party adapter evidence parsing and manifest provenance are trusted application boundaries. The database independently checks posting invariants and contains no external calls or approximate financial totals.

Finalization takes the same run lock. It checks the ordered marker chain, cycle freedom, terminal page, full returned bounds, absence of gaps, and durable membership for the observed page manifest. A run with a verified terminal page and incomplete independent evidence can seal its durable transcript. Only a separately supplied, matching independent manifest advances the checkpoint. A missing manifest leaves independent coverage Unknown. An observed manifest mismatch prevents the checkpoint and can coexist with agreeing balances. An empty interval still requires a terminal bounded page and an independently verified empty manifest for checkpoint advancement.

Restart starts a new run at the requested inclusive beginning, including overlaps. Global record identity prevents repeated financial posting, and each run receives its own membership. Checkpoints are scoped evidence of verified intervals and never authorize skipping intervening history. Advancing an end requires a new verified run covering the entire interval from that same start. Application failures seal the run as failed with a diagnostic. An abrupt process termination can leave an open run and its partial evidence for inspection. The next capture starts a separate run. No reconciliation reads an open run.

Reconciliation checks the seal before reading immutable membership and movements under ordinary READ COMMITTED. Later overlapping captures can associate existing records with other runs and post additional records. They cannot change what a sealed run reads. Opening and closing observations are independent historical reads at First minus one and Last. C# persists the calculated totals, statuses and reason flags together with available observations in one SQL transaction. An unavailable or mismatched observation leaves balance agreement Unknown. A scope or sequence mismatch is recorded separately for opening and closing. A mismatched opening cannot contribute to calculated closing, and a mismatched closing cannot contribute to a difference. Supplied observations remain attached to the assessment with their actual identities and sequences. The SQL procedure accepts those observations in a table-valued parameter, inserts them atomically with the assessment, and reloads them from their own keys. The observation and its evidence share a network as required by Core. The raw payload is optional for adapters implementing the existing balance-only port.

Migration 003 leaves observation rows written under 001–002 intact. Those versions derived the observation scope and stored sequence from the run. The original identities cannot be recovered reliably. Reads of results linked to those legacy observations fail explicitly, and a new reconciliation with freshly sourced observations can produce a verifiable result for the same sealed run.

## Verification

Run the SQL-free CLI preview and Web test host from the [README](../README.md). To build the solution and exercise the deployment manifest and other offline deployment checks:

```powershell
dotnet restore AvklareRecon.slnx
dotnet build AvklareRecon.slnx --no-restore
dotnet test tests/Avklare.Recon.Deployment.Tests --no-build
```

The snapshot passed the offline CLI and Web checks, XML generation and comparison, and the focused deployment checks. The deployment suite skips its three SQL integration cases when the required opt-in connections are absent. The SQL-backed Web suite expects a configured fixture and can fail during setup when run without one. The standalone format tests require `AVKLARE_CAMT053_XSD` pointing to the [pinned schema](camt053-artifacts.md#schema-provenance-and-provisioning). The managed-wallet helper test uses Windows Node.js and its locked dependencies under `tools/managed-wallet`.

### Guarded SQL workflows

| Workflow | Prerequisites |
| --- | --- |
| Durable CLI capture, statement issuance, and data integration tests | Windows Integrated Authentication to the pre-created and authorized `AvklareRecon_Test` database. Set `AVKLARE_CAPTURE_SQL_TEST` in the test shell. First CAMT.053 emission also needs `AVKLARE_CAMT053_XSD`. |
| Signed-in Web and Web integration tests | An approved curated release and restricted principals. Follow the [Web setup](operations/web-development.md#configure-the-guarded-web-host). The SQL fixture needs the capture test connection and the applicable `AVKLARE_IDENTITY_SQL_TEST` or `AVKLARE_DEPLOYMENT_SQL_TEST` connection. |
| Deployment lifecycle and preservation tests | The explicit `AVKLARE_DEPLOYMENT_SQL_TEST` and `AVKLARE_CAPTURE_SQL_TEST` connections, authorized test targets, and the operator-prepared release and fixture state for the case. |

The CLI and SQL guards check the configured and actual target. An arbitrary SQL instance cannot be substituted. Have the operator confirm the existing target and scope before running migration or any SQL test. Use encrypted SQL transport and keep connection details in local configuration. The public snapshot’s validation used the offline path. SQL-backed persistence, the release 28 journal assertion, and hosted deployment remain outside that validation.

On the approved target, the CLI `migrate` command explicitly applies the embedded TEST migrations. A repeat run should apply zero scripts. From the repository root with an approved target already configured, use:

```powershell
New-Item -ItemType Directory -Force .local/out | Out-Null
dotnet run --project src/Avklare.Recon.Cli -- migrate
dotnet run --project src/Avklare.Recon.Cli -- workflow baseline .local/out
```

The baseline workflow captures a new synthetic USD scope, checks history against an independent fixture manifest and compares separately supplied opening and closing observations. When it qualifies, the workflow issues a statement and delivers its XML. It reports IDs and the output digest for inspection. An interrupted delivery can be retried with `reemit <statement-id> <output-directory>` after artifact commit. Every workflow invocation creates its own fixture scope. The [issuance guide](statement-issuance.md) and [artifact contract](camt053-artifacts.md) describe the persistence and retry boundaries.
