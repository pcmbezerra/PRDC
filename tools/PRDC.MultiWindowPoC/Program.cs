namespace PRDC.MultiWindowPoC;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        bool autoMode = false;
        int transfers = 100;
        string? jsonOut = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--auto", StringComparison.OrdinalIgnoreCase))
            {
                autoMode = true;
            }
            else if (string.Equals(arg, "--transfers", StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Length
                && int.TryParse(args[i + 1], out int parsed)
                && parsed > 0)
            {
                transfers = parsed;
                i++;
            }
            else if (string.Equals(arg, "--json-out", StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Length)
            {
                jsonOut = args[i + 1];
                i++;
            }
        }

        return autoMode
            ? AutomatedPoCRunner.Run(transfers, jsonOut)
            : InteractivePoCShell.Run();
    }
}
