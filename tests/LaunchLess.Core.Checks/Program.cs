internal static partial class Program
{
    private static int _checks;

    private static async Task<int> Main()
    {
        try
        {
            RunLocalizationChecks();
            RunAppearanceCoreChecks();
            await RunEmulationAndMetadataGapChecksAsync();
            await RunEmulationFullPlanChecksAsync();
            await CheckDatabaseMigrationsAsync();
            await RunCorePortabilityAndServicesChecksAsync();
            await RunMigratedCoreServicesChecksAsync();
            await RunWave1ACoreServicesChecksAsync();
            await Option1SocialAndSyncChecks.RunAsync();
            await Block3MusicChecks.RunAsync();
            await RunLinuxPlayabilityChecksAsync();
            Console.WriteLine($"PASS: {_checks} core checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(description);

        _checks++;
    }
}
