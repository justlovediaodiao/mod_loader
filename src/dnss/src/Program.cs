namespace Dnss;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Contains("--service"))
        {
            try
            {
                return WindowsServiceHost.Run(ConfigPath(args));
            }
            catch (Exception ex)
            {
                Logger.Fallback("config error: " + ex.Message);
                return 1;
            }
        }

        return Cli.Run(args);
    }

    private static string ConfigPath(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] is "--config" or "-c")
            {
                return Path.GetFullPath(args[i + 1]);
            }
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config.ini"));
    }
}
