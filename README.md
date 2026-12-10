# Logoff Day API

The .NET 10 Azure Function serves the currently approved public UK planning-data snapshot at `GET /v1/planning-data`. It reads a private Azure Blob container and preserves the original JSON bytes. It accepts no personal plan data.

This is the first, unsigned deployment for testing the publishing path. The versioned sample comes from the iOS repository. The updater, signing, and the iOS download and cache are separate work. Keep the app using the bundled sample until signature verification is in place.

## Prepare the data

1. In Azure Storage, open or create the private container **planning-data**. It can be in a different storage account from the Function App’s runtime storage.
2. Upload [the sample snapshot](samples/snapshots/uk-planning-2026-11-v2.json) under `snapshots/uk-planning-2026-11-v2.json`. In the portal upload dialog, use **Advanced → Upload to folder** and enter `snapshots`.
3. Upload [current.json](samples/current.json) to the root of that container. Update the pointer only after uploading and validating the new immutable snapshot.
4. In the Function App, enable a system-assigned identity in **Settings → Identity**. In the **planning-data** container, assign that identity **Storage Blob Data Reader** through **Access Control (IAM)**.
5. In the Function App’s **Settings → Environment variables → App settings**, add `PLANNING_DATA_STORAGE_ACCOUNT` with the storage **account name**, then apply the changes.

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

Expect HTTP `200`, a JSON response with version `uk-planning-2026-11-v2`, and an `ETag` header. Repeat with that value in `If-None-Match` to check for `304`.

## Local checks

```sh
dotnet test tests/LogoffDay.Api.Tests --configuration Release
dotnet publish src/LogoffDay.Api --configuration Release --output artifacts/api
```

The tests use in-memory blobs and exercise the endpoint with the committed sample. A local live Functions host requires Azure Functions Core Tools and an identity with access to the configured container.

## Scraper infrastructure

The scraper has its own .NET 10 Flex Consumption Function App, **logoffday-scraper**, in Central US. Its Azure Functions runtime uses the dedicated **logoffdayscraperruntime** storage account. The deployment currently contains only the Functions host. It has no scheduled or HTTP functions.

The scraper's system-assigned identity can read approved snapshots in **logoffdaydata / planning-data** and write drafts to the private **logoffdaydata / planning-candidates** container. Publishing is a separate step. The scraper cannot overwrite the approved snapshots or `current.json`. Its data storage settings are `PLANNING_DATA_STORAGE_ACCOUNT`, `PLANNING_DATA_SOURCE_CONTAINER`, and `PLANNING_DATA_CANDIDATE_CONTAINER`.

[Build and deploy scraper](.github/workflows/scraper.yml) uses the repository's existing GitHub OIDC configuration. The deployment identity has **Website Contributor** scoped to each of the API and scraper Function Apps. Scraper-only changes build on pull requests and deploy to the scraper on pushes to `main`. API changes use the API workflow. Both workflows also support manual runs on `main`.
