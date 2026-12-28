namespace RSMatrix.Desktop;

/// <summary>With a password, the app signs in right away. Repeat --user to start another local test account.</summary>
public sealed record StartupAccount(string? UserId = null, string? Password = null, string? Homeserver = null,
    string? RecoveryKeyFile = null);

public sealed record StartupOptions(string? DataDirectory, bool Verbose, IReadOnlyList<StartupAccount> Accounts)
{
    public static StartupOptions Parse(IReadOnlyList<string> args)
    {
        string? directory = null;
        var verbose = false;
        var accounts = new List<StartupAccount>();
        var account = new StartupAccount();
        void StartNextIf(bool alreadySet)
        {
            if (!alreadySet)
                return;
            accounts.Add(account);
            account = new();
        }
        for (var i = 0; i < args.Count; i++)
        {
            string Value() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--verbose": verbose = true; break;
                case "--data-dir": directory = Value(); break;
                case "--user":
                    StartNextIf(account.UserId != null);
                    account = account with { UserId = Value() };
                    break;
                case "--password":
                    StartNextIf(account.Password != null);
                    account = account with { Password = Value() };
                    break;
                case "--homeserver":
                    StartNextIf(account.Homeserver != null);
                    account = account with { Homeserver = Value() };
                    break;
                case "--recovery-key-file":
                    StartNextIf(account.RecoveryKeyFile != null);
                    account = account with { RecoveryKeyFile = Value() };
                    break;
                default: throw new ArgumentException($"Unknown option {args[i]}.");
            }
        }
        if (account.UserId != null || account.Password != null || account.Homeserver != null || account.RecoveryKeyFile != null)
            accounts.Add(account);
        return new StartupOptions(directory, verbose, accounts);
    }
}
