using System;
using System.IO;

class SetupReceiptFixture
{
    static int Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            return 3;
        var marker = Environment.GetEnvironmentVariable("DROPSPACE_QA_LAUNCHES");
        if (!String.IsNullOrWhiteSpace(marker))
            File.AppendAllText(marker, args.Length == 0 ? "interactive\n" : "updated\n");
        return 0;
    }
}
