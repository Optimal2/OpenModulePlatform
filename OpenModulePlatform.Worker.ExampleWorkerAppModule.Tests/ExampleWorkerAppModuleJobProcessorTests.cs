using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Worker.ExampleWorkerAppModule.Models;
using OpenModulePlatform.Worker.ExampleWorkerAppModule.Services;

namespace OpenModulePlatform.Worker.ExampleWorkerAppModule.Tests;

public sealed class ExampleWorkerAppModuleJobProcessorTests
{
    /// <summary>
    /// A stop request must not reach the writes of the final status. Nothing listens on the
    /// configured port, so an attempted write fails with a connection error that the processor
    /// logs, while a write that saw the stop token would throw a cancellation instead.
    /// </summary>
    [Fact]
    public async Task Stop_request_does_not_cancel_the_write_of_the_final_status()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OmpDb"] =
                    "Server=tcp:127.0.0.1,1;Database=unused;Integrated Security=true;Connect Timeout=1;Pooling=false"
            })
            .Build();
        var processor = new ExampleWorkerAppModuleJobProcessor(
            NullLogger<ExampleWorkerAppModuleJobProcessor>.Instance,
            new ExampleWorkerAppModuleJobRepository(new SqlConnectionFactory(configuration)));

        var error = await Record.ExceptionAsync(() => processor.ProcessOneAsync(
            Guid.NewGuid(),
            new ExampleWorkerAppModuleOptions(),
            new ExampleWorkerAppModuleJobWorkItem { JobId = 1, RequestType = "test", PayloadJson = "{}" },
            new CancellationToken(canceled: true)));

        Assert.Null(error);
    }
}
