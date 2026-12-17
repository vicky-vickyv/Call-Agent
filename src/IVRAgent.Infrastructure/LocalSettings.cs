namespace IVRAgent.Infrastructure;

// THIS PC's own settings, next to appsettings.json and git-ignored: everything that identifies a machine, a client or an environment lives here, and
// appsettings.json keeps only defaults that work anywhere. Two files are read, the second after (and over) the first:
//   appsettings.local.json                 for every environment
//   appsettings.<Environment>.local.json   for one (appsettings.Development.local.json when run from Visual Studio)
// They are read after all other sources, so what they hold wins over appsettings.json, user-secrets and environment variables: leave out every entry you set
// elsewhere (an empty value here is a value). appsettings.local.example.json is the same file without values, to copy.
public static class LocalSettings
{
    public const string GeneralFileName = "appsettings.local.json";

    public static string FileName(string environment) => $"appsettings.{environment}.local.json";

    // The names of the files this PC may have, in the order they are read
    public static IReadOnlyList<string> FileNames(string environment) => [GeneralFileName, FileName(environment)];

    // CALLAGENT_LOCAL_SETTINGS=off: neither file is read (the tests set it, so that a developer's own file never reaches them)
    public const string SwitchVariable = "CALLAGENT_LOCAL_SETTINGS";

    // folder: the project folder (the content root). A file that is not there is simply not used.
    public static IConfigurationBuilder AddLocalSettings(this IConfigurationBuilder builder, string environment, string folder)
    {
        if (string.Equals(Environment.GetEnvironmentVariable(SwitchVariable), "off", StringComparison.OrdinalIgnoreCase))
            return builder;
        foreach (var name in FileNames(environment))
            builder.AddJsonFile(Path.Combine(folder, name), optional: true, reloadOnChange: false);
        return builder;
    }
}
