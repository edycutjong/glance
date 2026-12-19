using System.Runtime.InteropServices;
using Glance.Core;

// P1a: proves the soak console builds and runs against Glance.Core. The 1,000-session bot arrives in P1e;
// until then this prints its identity and exits 2 if asked to soak, so nothing can mistake it for a result.
Console.WriteLine(GlanceInfo.Describe("none (H1 logic soak)", RuntimeInformation.FrameworkDescription));
if (args.Contains("--sessions"))
{
    Console.Error.WriteLine("soak: not implemented yet (P1e); no numbers produced");
    return 2;
}

return 0;
