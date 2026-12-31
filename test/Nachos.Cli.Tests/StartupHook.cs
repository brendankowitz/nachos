/// <summary>
/// Runs in a process that names this assembly in <c>DOTNET_STARTUP_HOOKS</c>, before its own code, and writes a line to the
/// console when that process ends. .NET prescribes the name, the method and that there is no namespace.
/// </summary>
internal static class StartupHook
{
    internal const string Line = "written to the console";

    public static void Initialize() => AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.WriteLine(Line);
}
