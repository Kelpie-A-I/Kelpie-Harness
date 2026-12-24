internal static class HostStorageRoots
{
    internal static string SubagentProfiles => Environment.GetEnvironmentVariable("KELPIE_SUBAGENT_PROFILES") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "Kelpie", "Harness", "subagents");

    internal static string[] VaultExclusions()
    {
        string[] settings = ["KELPIE_WORKSPACE", "KELPIE_WORKTREES", "KELPIE_CHECKPOINTS", "KELPIE_ARCHIVE", "KELPIE_CHATGPT_STORE"];
        return settings.Select(Environment.GetEnvironmentVariable).OfType<string>().Where(x => x.Length > 0)
            .Append(Environment.CurrentDirectory).Append(SubagentProfiles).ToArray();
    }
}
