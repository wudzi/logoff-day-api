using System.Text.RegularExpressions;
using Azure.Communication.Email;
using Azure.Identity;
using Azure.Storage.Blobs;
using LogoffDay.Api;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices((context, services) =>
    {
        var connection = context.Configuration["SUPPORT_EMAIL_CONNECTION_STRING"];
        var sender = context.Configuration["SUPPORT_EMAIL_SENDER"];
        services.AddSingleton(new SupportEmail(
            string.IsNullOrWhiteSpace(connection) ? null : new EmailClient(connection),
            sender));

        var account = context.Configuration["PLANNING_DATA_STORAGE_ACCOUNT"];
        if (account is not null && Regex.IsMatch(account, "\\A[a-z0-9]{3,24}\\z"))
        {
            var client = new BlobContainerClient(
                new Uri($"https://{account}.blob.core.windows.net/planning-data"),
                new DefaultAzureCredential());
            services.AddSingleton(new SnapshotStore(client));
        }
        else
        {
            services.AddSingleton(new SnapshotStore(null));
        }
    })
    .Build();

await host.RunAsync();
