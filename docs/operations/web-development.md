# Web walkthrough and local setup

## Wallet A/B walkthrough

The walkthrough uses two fictional XRP wallets and four sample payments across two periods. It runs on the signed-in Web host or in the offline test host described in the [README](../../README.md#walk-through-wallet-a-and-wallet-b).

1. In the signed-in host, open **Wallets → Demo wallets → Wallet A**. Review the opening balance, payments, sender fees and closing balance, then return to **Wallets** and repeat for **Wallet B**.
2. In **Reconciliation**, choose a period and scenario, then select **Run sample**. Each payment carries a 10-drop sender fee. Compare the calculated closing balance with the separate fixture observation. Baseline balances agree and independent history coverage is unknown. **Evidence** links to both wallets’ detailed checks.
3. Select **Download sample CAMT.053** from either wallet’s baseline or from **Statements**. Both files are bundled `camt.053.001.02` samples covering both periods. Their rows come from the embedded plan, and the preview has no sealed capture for durable issuance. See the [Business Central import result and sample verification](../camt053-artifacts.md#business-central-import).

## Configure the guarded Web host

Use the .NET 10 SDK and patched ASP.NET Core 10 runtime. The signed-in host requires an operator-provisioned SQL test database, reviewed curated release, restricted runtime login, persistent local Identity keys and approved application test account. The test target must satisfy the built-in guard checks. The snapshot’s offline Web tests exercise the sample routes in memory. Signed-in persistence, actual grants and the deployment lifecycle require separate SQL-backed validation.

1. Open `AvklareRecon.slnx` in Visual Studio and select **Avklare Recon Web**. Create a local `Avklare.Recon.Web` Project launch profile for the `Development` environment with a loopback HTTPS origin such as `https://localhost:<https-port>`. Run `dotnet dev-certs https --check --trust` as the same Windows user. If a trusted certificate is needed, use `dotnet dev-certs https --trust` and approve the Windows prompt.
2. Have an authorized operator provision the reviewed curated release and map the restricted login to `AvklareWebRuntime`. The migration tool reports the current release and hash without opening SQL:

   ```powershell
   dotnet run --project src/Avklare.Recon.Migrations -- describe
   ```

3. Set the local configuration below. Use Visual Studio **Manage User Secrets** for local settings and a protected provider for credentials. Press **F5** and sign in at `https://localhost:<https-port>/account/login`. Keep managed wallets, guided runs and live funding disabled for the sample walkthrough.

| Settings | Values |
| --- | --- |
| `Identity:PublicOrigin`, `Identity:ApplicationName` | Exact loopback HTTPS origin and a stable local application name |
| `Identity:KeysDirectory`, `Identity:KeyProtection`, `Identity:LocalValidation` | Operator-owned protected directory outside the checkout, `DpapiCurrentUser`, and `true` |
| `WebSql:Connection` | Encrypted connection to the approved target. Use a restricted Windows identity or the protected local password-file mode. |
| `WebSql:Endpoint`, `WebSql:Server`, `WebSql:Database`, `WebSql:Principal`, `WebSql:ReleaseHash` | Independently expected connection endpoint, actual SQL Server and database, effective database user, and reviewed curated release hash |

The local password-file mode uses `Server=lpc:<local-sql-server>` and `WebSql:PasswordFile`, the absolute path to an operator-protected Windows DPAPI CurrentUser ciphertext. The connection setting omits the password. This mode requires Windows Development, a loopback origin, SQL Server shared memory, and the guarded Identity test database. Start Web as the same Windows user who protected the file.

Web checks the actual server, database, principal, release and effective grants before serving requests. The combined login covers account persistence and owner-facing procedures for portfolios and opening observations. Financial stores, managed custody, worker execution, deployment and SQL administration have separate authorization boundaries. The host performs no startup migration.

If startup fails, check the first error line, the exact origin and expected target settings, the role grants, and the release hash. Keep connection details and credentials private. Hosted compatibility requires its own validation and configuration.

