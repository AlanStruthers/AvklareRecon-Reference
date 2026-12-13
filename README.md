# Avklare Recon

Avklare Recon is a .NET reference implementation for reconciling XRP Ledger wallet activity and producing ISO 20022 CAMT.053 statement files. It traces a closing balance back to an opening observation, payments, and network fees. It also records what the available evidence says about whether the transaction history is complete.

This repository includes a SQL-free CLI preview, an interactive walkthrough with two fictional XRP wallets, and the code for a guarded SQL Server workflow that issues and stores statements. You can try the preview or inspect the sample XML before setting up the Web application.

## Try it without SQL

From the repository root, run this with the .NET 10 SDK. The first run may download NuGet packages.

```powershell
dotnet run --project src/Avklare.Recon.Cli -- preview baseline
```

This synthetic USD example starts at **100**, captures **+15** in net activity, and calculates a closing balance of **115**. The closing observation also says **115**. The balances agree, and history coverage is **Unknown** because the preview has no independent record set.

## What a reconciliation establishes

Avklare Recon reports two findings for each account, asset, and period.

| Finding | Question it answers |
| --- | --- |
| **Balance agreement** | Does the opening balance plus the captured movements equal the separately observed closing balance? |
| **History coverage** | Does the available evidence establish that the capture contains every relevant record for the period? |

Two missing payments of **+7** and **−7** leave the same closing balance. A balance check alone would miss both. Conversely, a complete transaction history can expose an incorrect opening balance. Reporting both findings lets a reviewer see which conclusion the evidence supports.

The engine uses exact arithmetic. For native XRP, one drop is **0.000001 XRP**. Asset identity includes the network and, for issued assets, the issuer. Payments and network fees remain traceable to their source records.

## Walk through two XRP wallets

In the local Web application, choose **Wallets → Demo wallets → Wallet A** or **Wallet B**. Each wallet shows its payments, fees, opening balance, and calculated and observed closing balances across two fixture periods.

1. Run the baseline. Both wallets reconcile with a difference of zero.
2. Choose **Missing transaction** in **Reconciliation**. One sample payment and its fee are omitted from the captured activity. Compare the calculated closing balance with the unchanged observation.
3. Open **Evidence** to see the inputs to that comparison. Return to the baseline or open **Statements** to download the sample XML.

Open [Wallet A’s CAMT.053](src/Avklare.Recon.Web/Demonstration/Samples/avklare-sample-wallet-a-camt053.xml) or [Wallet B’s CAMT.053](src/Avklare.Recon.Web/Demonstration/Samples/avklare-sample-wallet-b-camt053.xml) directly. For local Web prerequisites, see the [Wallet A/B walkthrough and setup guide](docs/operations/web-development.md).

## Verified import into Business Central

Wallet A’s `camt.053.001.02` imported into a Business Central test company using **SEPA CAMT**. All seven signed amounts were preserved. The grid displayed the three network fees as `0.00`, and Page Inspection confirmed that each was stored as **−0.00001 XRP**. The imported closing balance matched **9.04997 XRP**.

The test covered Wallet A’s sample import into an unposted reconciliation. Wallet B import, the durable USD profile, and posting are outside the verified scope. See the [CAMT.053 profiles and verification notes](docs/camt053-artifacts.md).

## How capture becomes a statement

1. **Capture and seal evidence.** The durable workflow retains the capture transcript, source record identifiers, exact movements, and balance observations. Stable record and movement identities let capture retries reuse existing records without duplicating financial effects.
2. **Assess the period.** The reconciliation records history coverage and balance agreement separately. Missing observations, known gaps, and discrepancies stay visible in the result.
3. **Issue when eligible.** A Verified statement requires a sealed capture, independently verified complete history, and exact balance agreement. Issuance freezes the statement and its rendering inputs.
4. **Store and re-emit the artifact.** The workflow stores the XML bytes and their SHA-256 digest. Re-emission delivers the original bytes, so a retry can reproduce the exact file already issued.

The Web downloads are bundled fictional XRP samples. The guarded CLI issuance workflow uses a synthetic USD fixture to exercise durable capture, eligibility, issuance, and re-emission. See [durable capture](docs/durable-capture.md) and [statement eligibility](docs/statement-issuance.md).

## Architecture

| Component | Responsibility |
| --- | --- |
| Core | Source-independent financial types and exact arithmetic |
| XRPL adapter | Translates source records into movements and balance observations |
| Application | Coordinates capture, reconciliation, issuance, and delivery |
| SQL Server data layer | Persists evidence, reconciliations, and immutable artifacts |
| Formats | Renders CAMT.053 XML and validates it against a pinned schema |
| CLI and Web | Provide the in-memory preview, guarded workflows, and fictional wallet walkthrough |

See the [architecture overview](docs/architecture.md) for the project boundaries and dependencies.

## Verify the offline walkthrough

The Web tests exercise the fictional wallet walkthrough and download routes without provisioning SQL or launching the signed-in Web application.

```powershell
dotnet test tests/Avklare.Recon.Web.Tests --filter 'FullyQualifiedName~NativeXrpSampleTests|FullyQualifiedName~PrivateDemoSandboxTests'
```

Signed-in Web, durable issuance, and the deployment lifecycle require operator-provisioned SQL test targets that meet the repository’s guards. For the verification commands and prerequisites, see the [capture and testing guide](docs/durable-capture.md#verification).

[Apache 2.0 license](LICENSE)
