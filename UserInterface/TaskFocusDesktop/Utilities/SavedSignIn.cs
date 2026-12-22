using System;
using Windows.Security.Credentials;

namespace TaskFocusDesktop.Utilities;

public interface ISavedSignIn
{
    (string Username, string Password)? Read();
    void Save(string username, string password);
    void Forget();
}

internal sealed class SavedSignIn : ISavedSignIn
{
    private const string _resourceName = "TaskFocus";

    public (string Username, string Password)? Read()
    {
        PasswordCredential? credential;
        try
        {
            var credentials = new PasswordVault().FindAllByResource(_resourceName);
            credential = credentials.Count > 0 ? credentials[0] : null;
        }
        catch (Exception) { return null; }
        if (credential == null) return null;
        credential.RetrievePassword();
        return (credential.UserName, credential.Password);
    }

    public void Save(string username, string password)
    {
        var vault = new PasswordVault();
        vault.Add(new PasswordCredential(_resourceName, username, password));
        RemoveSavedSignIns(username);
    }

    public void Forget() => RemoveSavedSignIns();

    private static void RemoveSavedSignIns(string? usernameToKeep = null)
    {
        try
        {
            var vault = new PasswordVault();
            foreach (var credential in vault.FindAllByResource(_resourceName))
            {
                try
                {
                    if (usernameToKeep == null ||
                        !string.Equals(credential.UserName, usernameToKeep, StringComparison.OrdinalIgnoreCase))
                    {
                        vault.Remove(credential);
                    }
                }
                catch (Exception) { } // one failed removal should still allow the others
            }
        }
        catch (Exception) { } // the locker may be empty or unavailable
    }
}
