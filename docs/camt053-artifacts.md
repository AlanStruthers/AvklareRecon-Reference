# camt.053 artifacts and re-emission

Avklare Recon uses BankToCustomerStatementV02 (`camt.053.001.02`) for two separate paths.

| Path | Data | Delivery |
| --- | --- | --- |
| Web walkthrough | Fictional XRP wallet activity | Bundled Wallet A and Wallet B XML served by the baseline and Statements pages |
| Guarded CLI issuance | Native USD fixture with a qualifying persisted reconciliation | Immutable statement snapshot and stored XML under profile `camt.053.001.02-fixture-v1` |

## Business Central import

Wallet A’s `camt.053.001.02` sample imported into a Business Central test company using **SEPA CAMT**. All seven signed amounts were preserved. The grid displayed `0.00` for the three network fees, and **Page Inspection** confirmed that each was stored as **−0.00001 XRP**. The closing balance matched at **9.04997 XRP**. The test stopped at import into an unposted reconciliation. Compatibility remains unverified for Wallet B, the durable USD profile, other import formats and posting.

Open [Wallet A](../src/Avklare.Recon.Web/Demonstration/Samples/avklare-sample-wallet-a-camt053.xml) or [Wallet B](../src/Avklare.Recon.Web/Demonstration/Samples/avklare-sample-wallet-b-camt053.xml).

## Schema provenance and provisioning

The pinned XSD comes from the ISO 20022 Registration Authority's published [camt.053.001.02 schema](https://www.iso20022.org/sites/default/files/documents/messages/camt/schemas/camt.053.001.02.xsd), listed under Bank-to-Customer Cash Management V02 in the [ISO 20022 message archive](https://www.iso20022.org/catalogue-messages/iso-20022-messages-archive). Its SHA-256 is `d664afd198d1f36386a14e2bfd0505c80c1291a5357d8132aa6ab5443a6f2f3d`.

The ISO [repository intellectual property policy](https://www.iso20022.org/intellectual-property-rights) grants nonexclusive, royalty-free use of published repository information and retains contributors' rights. Redistribution permission was not verified, so this repository does not distribute or relicense the XSD. Obtain the publisher file separately, preserve its exact bytes, and configure a local schema path. First durable emission and sample generation require it. The renderer checks the checksum before schema compilation. Both schema and XML readers prohibit DTDs and disable external resolution. Document-provided schema locations and inline schemas are not loaded. The golden XML fixture is checked in as raw LF UTF-8 bytes and validated against the pinned local schema.

## Durable USD mappings and limits

| Field | Source and rule |
| --- | --- |
| Message and statement IDs | The issued statement GUID in 32-character lowercase hexadecimal. A replacement has a different GUID and file. |
| Electronic sequence and creation | Issued statement number, positive and at most 18 digits. Both creation fields use the immutable UTC issuance time and preserve fractional seconds. |
| Reporting period and balance dates | Frozen UTC start and exclusive end populate the period and OPBD/CLBD as-of cutoffs. The cutoffs reflect the issued period evidence and are not ledger close or entry booking timestamps. |
| Cash account | Frozen account code as Other ID (1–34 UTF-16 code units), frozen account name (1–70), and USD. No IBAN, BIC, or financial institution is supplied. |
| Entries | Every frozen movement in snapshot order, including zero after presentation. Amount is absolute. Negative is DBIT, nonnegative is CRDT. Entries are BOOK. The frozen movement component becomes the proprietary transaction code (1–35). |
| Entry trace | `E1`, `E2`, and so on in `NtryRef`. The statement GUID and ordinal address the exact frozen movement, while `AddtlNtryInf` carries the frozen sequence, record ID and source evidence value (up to 500 UTF-16 code units). |
| Classification | The immutable statement label appears in both the group header and statement information. Demonstration remains Demonstration even when balance agrees. |

The profile requires the reserved offline-fixture source, a native USD asset and a matching frozen USD rendering code. An issuer-bearing asset, XRPL source, or other asset or code is rejected. A matching string alone does not turn RLUSD, XRP, or a separately issued asset into ISO fiat. A future XRPL profile needs a reviewed asset representation and, where required, additional frozen evidence. Booking dates, value dates, available balances, counterparties and remittance information are omitted because the snapshot does not establish them. Missing required text and invalid XML characters fail explicitly. Text is never truncated.

Presentation uses Mission 006 version 1. It rounds exact running balances midpoint-to-even at the frozen scale (0–5), differences those balances for entry amounts, and independently rounds closing before checking equality with opening plus signed entries. Exact snapshot amounts remain intact. XML amounts must fit 18 total and five fractional digits. No further rounding is applied. UTF-8 without a BOM, LF structural newlines, invariant numeric text and fixed element order determine the exact bytes.

## Persistence and delivery

Application first looks up the statement ID and format family. On a miss it reads the issued snapshot, renders and validates it, then commits the candidate through SQL. The trusted renderer and application composition own schema validity and bind the correct family and profile to the renderer. SQL validates key tokens, the deterministic filename, length and independently calculated SHA-256, and checks the statement FK. It serializes first writers on the composite primary key and compares full bytes and metadata on replay. A different candidate raises a conflict. The 16 MiB bound applies to committed artifacts. SQL does not validate camt.053 semantics itself. The runtime role grants select and procedure execution and denies direct artifact writes. A trigger rejects updates and deletes. Privileged database administrators can override protections and must be governed separately.

Re-emission verifies stored SHA-256, length and identity and writes the original bytes using the committed profile and filename. It does not read the snapshot or use a renderer or schema. A retry after an unknown commit outcome can retrieve the same artifact. Superseded statements remain readable and keep their original artifacts.

Delivery takes a caller-selected existing local directory. Filenames use the safe format family token and statement GUID. Existing identical bytes are success. Different bytes are a conflict. A temporary file is created exclusively in the same directory, flushed and published without overwrite. Concurrent writers verify the winning file. Failed writes or moves remove only the caller's temporary file when cleanup is possible. The committed SQL row remains available for retry. Publication assumes a trusted directory on a local filesystem with a same-directory no-overwrite operation. The caller controls symlinks and reparse points in that directory, and simultaneous external mutation is outside the delivery contract. UNC and device paths are unsupported on Windows. SQL and the filesystem commit separately. There is no guarantee of directory-entry durability across power loss.

## Verify the sample XML

The Wallet A and Wallet B downloads cover fixture sequences 101–104 with synthetic UTC cutoffs. They use the same results as the baseline views. The sample renderer converts drops to XRP exactly at 1,000,000 drops per XRP. The sample amounts fit the pinned schema’s five fractional digits. The durable USD profile retains its own asset and presentation rules.

Obtain the XSD above as `.local/camt.053.001.02.xsd`. From the repository root, run:

```powershell
$schema = (Resolve-Path .local/camt.053.001.02.xsd).Path
$samples = (Resolve-Path src/Avklare.Recon.Web/Demonstration/Samples).Path
dotnet run --project src/Avklare.Recon.Web --no-launch-profile -- --generate-demo-camt053 $schema $samples
```

The command renders and schema-validates both samples. With existing files it compares the generated and bundled bytes. The offline Web tests also cover the download routes. Schema validation checks XML structure and constraints. The Business Central result above records the application import that was exercised.

SQL-backed artifact commit and re-emission tests require the [guarded test environment](durable-capture.md#verification). Re-emission reads the original stored XML bytes and does not require the XSD.
