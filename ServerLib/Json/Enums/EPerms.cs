namespace ServerLib.Json.Enums
{
    /// <summary>
    /// Account ranks. 0.5.0 (2026-12-01) permission rewrite: Blocked / User / Moderator / Admin / Owner. The numbers are
    /// the ones old account.json files already store ("Permission": -1..3), so nothing needs converting. Mod and Console
    /// are the old names of Moderator and Owner and stay as aliases (same values) for older code and plugins.
    /// The server console runs commands as Owner. server.json "admins" makes an account at least Admin.
    /// Use AdminController.RankName(rank) for display: Enum.ToString() may print either alias.
    /// </summary>
    public enum EPerms
    {
        Blocked = -1,
        User = 0,
        Moderator = 1,
        Mod = Moderator,
        Admin = 2,
        Owner = 3,
        Console = Owner
    }
}
