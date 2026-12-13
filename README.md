# Avklare Recon

Avklare Recon is a .NET reference implementation for reconciling XRP Ledger wallet activity, explaining balance discrepancies, and exporting ISO 20022 CAMT.053 statements. It checks transaction-history coverage and balance agreement separately.

## Try it without SQL

Use the .NET 10 SDK and run this from the repository root. First use may download NuGet packages.

```powershell
dotnet run --project src/Avklare.Recon.Cli -- preview baseline
```

The synthetic USD preview starts at **100**, captures **+15** net, and reports a calculated and observed closing balance of **115**. Balance agrees and history coverage is **Unknown** because the preview has no independent record set. Two missing payments of **+7** and **−7** would cancel out in the balance while leaving the history incomplete.

Explore the fictional XRP wallets in the [Wallet A/B walkthrough](docs/operations/web-development.md#wallet-ab-walkthrough). Open [Wallet A’s CAMT.053 XML](src/Avklare.Recon.Web/Demonstration/Samples/avklare-sample-wallet-a-camt053.xml) or [Wallet B’s CAMT.053 XML](src/Avklare.Recon.Web/Demonstration/Samples/avklare-sample-wallet-b-camt053.xml) directly.

**Verified in Business Central:** Wallet A’s `camt.053.001.02` imported using **SEPA CAMT**. All seven signed amounts were preserved. Page Inspection confirmed each of the three fees at **−0.00001 XRP**, and the closing balance matched at **9.04997 XRP**. The test stopped at import into an unposted reconciliation.

## Walk through Wallet A and Wallet B

In the Web application, open **Wallets → Demo wallets → Wallet A**, then repeat for **Wallet B**. Compare opening and closing balances, payments, and sender fees across two periods. In Reconciliation, choose Missing transaction to see how an omitted payment changes the difference between the calculated and observed closing balances. **Evidence** explains the two checks. **Statements** serves both bundled XML files. The [Web guide](docs/operations/web-development.md) covers the signed-in setup.

To exercise the same Razor walkthrough and download routes without setting up Web or SQL, run the offline Web tests:

```powershell
dotnet test tests/Avklare.Recon.Web.Tests --filter 'FullyQualifiedName~NativeXrpSampleTests|FullyQualifiedName~PrivateDemoSandboxTests'
```

## Sample downloads and durable statements

The two Web downloads are fictional XRP samples bundled with the application. The guarded CLI workflow captures and reconciles a synthetic USD fixture, then issues and stores an immutable statement when the evidence qualifies. Re-emission delivers the original stored XML bytes. See the [capture and testing guide](docs/durable-capture.md), [statement eligibility](docs/statement-issuance.md), and [CAMT.053 profiles and verification](docs/camt053-artifacts.md).

The offline preview, Web walkthrough tests, and XML samples can be checked from a fresh checkout. Signed-in Web, durable capture and issuance, and deployment validation require operator-provisioned SQL test targets that match the existing guards. See the [verification commands and prerequisites](docs/durable-capture.md#verification) and the [architecture overview](docs/architecture.md).

See the [Apache 2.0 license](LICENSE).

