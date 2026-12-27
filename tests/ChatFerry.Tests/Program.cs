using System;
using System.Linq;
using System.Threading.Tasks;

namespace ChatFerry.Tests;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var runner = new TestRunner();

        CoreFormatTests.Register(runner);
        BridgeTests.Register(runner);
        SystemTests.Register(runner);
        RuntimeTests.Register(runner);

        // Integration checks need a running service, so they are opt-in.
        if (args.Any(a => string.Equals(a, "--live", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine("Live checks enabled (set CHATFERRY_LIVE_URL to override the shim address).");
            LiveTests.Register(runner);
        }

        // These actually launch bundled processes, so they are opt-in too.
        if (args.Any(a => string.Equals(a, "--runtime", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine("Runtime checks enabled (launches the bundled bridge and wcferry injector).");
            RuntimeLiveTests.Register(runner);
        }

        return await runner.RunAsync().ConfigureAwait(false);
    }
}
