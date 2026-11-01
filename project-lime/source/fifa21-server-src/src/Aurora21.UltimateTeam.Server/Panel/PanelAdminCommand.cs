namespace Aurora21.UltimateTeam.Server.Panel;

/// <summary>
/// <c>panel-admin set NAME --file FILE [--role admin|viewer]</c> (the password is the first line of standard input, so it
/// never appears in a command line, process list or log), <c>panel-admin remove NAME --file FILE</c> and
/// <c>panel-admin list --file FILE</c>. Since 3.0.3 the administrator is fixed (kevin): <c>set</c> and <c>remove</c> are
/// refused and <c>list</c> names kevin.
/// </summary>
public static class PanelAdminCommand
{
    public static int Run(IReadOnlyList<string> positionals, string file, string? role)
    {
        var admins = new PanelAdmins(file);
        var action = positionals.Count > 0 ? positionals[0] : "";
        try
        {
            switch (action)
            {
                case "list" when positionals.Count == 1:
                    foreach (var (name, accountRole) in admins.List()) Console.WriteLine($"{name}\t{PanelAdmins.RoleName(accountRole)}");
                    return 0;
                case "set" when positionals.Count == 2:
                    // The administrator is built in (PanelAdmins): refused before any password is read.
                    admins.Set(positionals[1], "", PanelRole.Admin);
                    return 1;
                case "remove" when positionals.Count == 2:
                    admins.Remove(positionals[1]);
                    return 1;
                default:
                    Console.Error.WriteLine("usage: panel-admin set NAME --file FILE [--role admin|viewer] | remove NAME --file FILE | list --file FILE");
                    return 2;
            }
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine($"error: {error.Message}");
            return 1;
        }
    }
}
