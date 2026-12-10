# Logoff Day API

## Website support

`POST /v1/support` accepts the public website's email address and plain-text question. Add `https://logoffday.app` to the Function App's allowed CORS origins. Configure `SUPPORT_EMAIL_CONNECTION_STRING` and `SUPPORT_EMAIL_SENDER` in the Function App for the linked Azure Communication Services sender. Keep the connection string in Azure settings and out of source control. Replies use the supplied email address, while all submissions go to `support@logoffday.app`.

The recipient needs working inbound mail routing, which is configured separately from the Azure sender. When that routing is enabled, send a synthetic question from the public form and confirm it arrives in the inbox. The API does not store submissions. Keep email bodies and reply addresses out of diagnostics.

The .NET 10 Azure Function serves the approved UK financial snapshot at `GET /v1/planning-data`. The scraper, API and iOS app share the [combined snapshot shape](samples/snapshots/uk-financial-2026-12-v1.json). The same payload contains planning observations and assumptions alongside verified tax-year rules. The API serves the original bytes and a detached P-256 SHA-256 signature in `X-LogoffDay-Signature`. The app pins the publishing public key. The service accepts no personal plan data.

## Prepare the data

1. Create the private **planning-data** container.
2. Upload the reviewed and signed financial snapshot and its `current.json` pointer using the approval steps below. The root pointer contains the versioned blob path and its detached signature. Snapshot files live under `snapshots/`.
3. In the Function App, enable a system-assigned identity in **Settings → Identity**. In the **planning-data** container, assign that identity **Storage Blob Data Reader** through **Access Control (IAM)**.
4. In the Function App’s **Settings → Environment variables → App settings**, add `PLANNING_DATA_STORAGE_ACCOUNT` with the storage account name, then apply the changes.

The data reader identity can access the container. Public callers can only read the selected snapshot through the endpoint. If the pointer or snapshot is missing or invalid, the API returns `503`. Successful responses include an ETag and a five-minute cache lifetime. A matching `If-None-Match` returns `304`.

## Connect GitHub Actions to Azure

The workflow runs tests on Linux and deploys to the **logoffday-api** Function App from `main`. Deployment is skipped until its three GitHub repository variables are set.

1. In Azure, create a **user-assigned managed identity** named `logoffday-api-deploy` in the Function App’s resource group. This is separate from the Function App’s own data reader identity.
2. On the deployment identity, open **Federated credentials → Add credential**. Pick the GitHub Actions scenario, enter organization `wudzi` (ID `51097383`) and repository `logoff-day-api` (ID `1491802385`), then choose entity type **Branch** and branch `main`. The resulting immutable subject should be `repo:wudzi@51097383/logoff-day-api@1491802385:ref:refs/heads/main`.
3. On the **Function App** itself, open **Access Control (IAM)** and assign **Website Contributor** to the deployment identity. Scope that assignment to the app.
4. In GitHub, open **Settings → Secrets and variables → Actions → Variables** and add `AZURE_CLIENT_ID` from the deployment identity, plus `AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID` for the Function App’s subscription. All three are IDs. OIDC handles authentication without a password or publish profile.
5. In GitHub **Actions → Test and deploy API**, choose **Run workflow** on `main`. Later pushes to `main` deploy automatically after tests pass.

[Microsoft’s GitHub Actions deployment guide](https://learn.microsoft.com/azure/azure-functions/functions-how-to-github-actions)

## Verify the first deployment

```sh
curl --fail-with-body -i https://logoffday-api-c9fxe6g7hbb2dghu.centralus-01.azurewebsites.net/v1/planning-data
```

Expect HTTP `200`, the combined JSON snapshot, an `X-LogoffDay-Signature` header and an `ETag` header. Repeat with that ETag in `If-None-Match` to check for `304`. The route version identifies the public endpoint. The snapshot schema and revision govern compatibility and update order.

## Local checks

```sh
dotnet test tests/LogoffDay.Api.Tests --configuration Release
dotnet publish src/LogoffDay.Api --configuration Release --output artifacts/api
```

The tests use in-memory blobs and exercise the endpoint with the committed sample. A local live Functions host requires Azure Functions Core Tools and an identity with access to the configured container.

## Official-source updater

The scraper has its own .NET 10 Flex Consumption Function App, **logoffday-scraper**, in Central US. Its Azure Functions runtime uses the dedicated **logoffdayscraperruntime** storage account. It runs daily at 13:15 UTC using the `StagePlanningData` timer. It has no public HTTP endpoint.

The scraper's system-assigned identity can read approved snapshots in **logoffdaydata / planning-data** and write drafts to the private **logoffdaydata / planning-candidates** container. Publishing is a separate step. The scraper cannot overwrite the approved snapshots or `current.json`. Its data storage settings are `PLANNING_DATA_STORAGE_ACCOUNT`, `PLANNING_DATA_SOURCE_CONTAINER`, and `PLANNING_DATA_CANDIDATE_CONTAINER`.

[Build and deploy scraper](.github/workflows/scraper.yml) uses the repository's existing GitHub OIDC configuration. The deployment identity has **Website Contributor** scoped to each of the API and scraper Function Apps. Scraper-only changes build on pull requests and deploy to the scraper on pushes to `main`. API changes use the API workflow. Both workflows also support manual runs on `main`.

### Sources and review

| Data | Official source | Handling |
| --- | --- | --- |
| UK CPI annual rate | [ONS series D7G7](https://www.ons.gov.uk/economy/inflationandpriceindices/timeseries/d7g7/mm23) | Reads the latest observation and publication date from the ONS API. Validates the series and date. |
| Bank Rate | [Bank of England rate history](https://www.bankofengland.co.uk/boeapps/database/Bank-Rate.asp) | Reads the dated rate changes. An unchanged rate with an older effective date keeps the approved observation. |
| Full new State Pension amount | [DWP benefit and pension rates](https://www.gov.uk/government/publications/benefit-and-pension-rates-2026-to-2027) | Finds the DWP HTML table through the GOV.UK Content API, then extracts the full weekly amount by tax-year column. Proposed rates stay in the review evidence. |
| Income Tax and NI | [HMRC income tax](https://www.gov.uk/income-tax-rates), [Scottish Income Tax](https://www.gov.uk/scottish-income-tax) and [HMRC employer thresholds](https://www.gov.uk/guidance/rates-and-thresholds-for-employers-2026-to-2027) | Builds the applicable tax bands, Personal Allowance and taper, and monthly category A NI rates directly in the app schema. Upcoming-year evidence is retained for review. |
| Private pensions and State Pension age | [HMRC pension tax guide](https://www.gov.uk/tax-on-your-private-pension), [minimum pension age](https://www.gov.uk/government/publications/increasing-normal-minimum-pension-age/increasing-normal-minimum-pension-age), [Pensions Regulator earnings thresholds](https://www.thepensionsregulator.gov.uk/en/employers/new-employers/im-an-employer-who-has-to-provide-a-pension/declare-your-compliance/ongoing-duties-for-employers/earnings-thresholds) and [DWP State Pension age timetable](https://www.gov.uk/government/publications/state-pension-age-timetable/state-pension-age-timetable) | Builds pension allowances, tax relief, monthly qualifying earnings and the normal minimum pension age transition directly in the app schema. DWP State Pension age cohort tables are retained as evidence for the app’s date logic. |

Each run stages review evidence at `candidates/<id>.json` and the exact app payload at `drafts/<id>.json` in the private candidate container. The review file records the payload SHA-256, source URLs, available publication dates, proposed rates and detected changes. The payload retains previously approved rule years and adds the current year when official sources cover it. An ambiguous or malformed required source fails the run. The approved snapshot remains available.

### Approve and publish

1. Download the matching review file and draft. Check effective dates, source changes and figures. Run the calculation regressions before approving statutory changes.
2. Run `python3 scripts/prepare-approved-snapshot.py review.json draft.json <publishing-key.pem> <new-output-directory>`. For subsequent approvals pass `--current <current-approved-snapshot.json>`. The script checks that the draft matches the review file's SHA-256 and advances the approved revision. It signs the original bytes and writes the immutable snapshot and `current.json`. The private key stays outside this repository, the Function Apps and GitHub Actions.
3. Upload the prepared versioned file to **planning-data** with an if-none-match condition of `*` to protect immutable versions. Verify the stored bytes. Then upload `current.json` with **If-None-Match** set to `*` for the initial publication or **If-Match** set to the previously read pointer ETag for an update. If another approval won the race, restage and review against that snapshot.
4. Check that `GET /v1/planning-data` returns the approved bytes and `X-LogoffDay-Signature`, and that repeating the GET with the returned ETag produces `304`.

The app includes a known-good copy and verifies downloaded snapshots before caching. Keep a secure backup of the dedicated publishing key. A key replacement requires distributing a build with the new public key before publishing updates signed only by that key.

The updater skips future-year pages that return a 404 and records which ones are unavailable. Other source failures leave the approved snapshot in place and fail the job so Azure can retry. Identical results resolve to the same candidate blob, and the upload only succeeds if that blob doesn't already exist. The Azure blob's modification date records when the candidate was first staged.

Run the updater checks locally with `dotnet test tests/LogoffDay.Scraper.Tests --configuration Release`. They use self-contained fixture responses. Network access is required for a live source check or a scheduled Azure run.
