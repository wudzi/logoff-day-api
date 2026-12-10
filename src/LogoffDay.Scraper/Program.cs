using System.Text.RegularExpressions;
using Azure.Identity;
using Azure.Storage.Blobs;
using LogoffDay.Scraper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

await new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices((context, services) =>
    {
        services.AddSingleton(_ =>
        {
            var account = context.Configuration["PLANNING_DATA_STORAGE_ACCOUNT"];
            var source = context.Configuration["PLANNING_DATA_SOURCE_CONTAINER"];
            var candidate = context.Configuration["PLANNING_DATA_CANDIDATE_CONTAINER"];
            if (account is null || !Regex.IsMatch(account, @"\A[a-z0-9]{3,24}\z") ||
                source != "planning-data" || candidate != "planning-candidates")
            {
                throw new InvalidOperationException("Configure the two separate Logoff Day planning data containers.");
            }

            var service = new BlobServiceClient(new Uri($"https://{account}.blob.core.windows.net"), new DefaultAzureCredential());
            return new ScraperStorage(service.GetBlobContainerClient(source), service.GetBlobContainerClient(candidate));
        });
        services.AddSingleton(_ =>
        {
            var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All });
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LogoffDay/1.0 (https://logoffday.app/support/)");
            return new PublicSources(http);
        });
    })
    .Build()
    .RunAsync();
