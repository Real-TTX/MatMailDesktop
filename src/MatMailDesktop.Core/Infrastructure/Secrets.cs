using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace MatMailDesktop.Core.Infrastructure;

/// <summary>
/// Keeps the keys of MatMail servers and the passwords of providers where only this user can read them: on Windows encrypted by the system (DPAPI) in the data folder, on a Mac in the keychain, on Linux in
/// the keyring of the desktop. With a separate data folder (<see cref="AppPaths.IsSeparate"/>) on a Mac or Linux they are files only the user can read.
/// </summary>
/// <remarks>A name has only letters, digits, dots and hyphens; it says what the secret is for, never a person.</remarks>
public sealed class Secrets(AppPaths paths)
{
    private const string Service = "info.schmoldt.matmail.desktop";
    private static readonly byte[] Entropy = "MatMail.Secrets"u8.ToArray();
    private readonly Lock _gate = new();
    /// <summary>Asking the keychain starts a program; each secret is asked for once.</summary>
    private readonly Dictionary<string, string?> _known = [];

    private bool UsesKeychain => OperatingSystem.IsMacOS() && !paths.IsSeparate;
    private bool UsesKeyring => OperatingSystem.IsLinux() && !paths.IsSeparate;
    private string FileOf(string name) => Path.Combine(paths.DataFolder, "secrets", name);

    public void Save(string name, string value)
    {
        lock (_gate)
        {
            // Encoded, so that no character of a password means something to the program that takes it.
            var text = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
            if (OperatingSystem.IsLinux() && UsesKeyring) Business.LinuxApp.SaveSecret(Service, name, text);
            // Over the input, not as an argument: every program can see the arguments of the others.
            else if (UsesKeychain) RunSecurity($"add-generic-password -U -a {name} -s {Service} -w {text}\n");
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FileOf(name))!);
                var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var stream = new FileStream(FileOf(name), options);
                stream.Write(OperatingSystem.IsWindows() ? Protect(text) : Encoding.UTF8.GetBytes(text));
            }
            _known[name] = value;
        }
    }

    public string? Read(string name)
    {
        lock (_gate)
        {
            if (_known.TryGetValue(name, out var known)) return known;
            var found = Load(name);
            // A closed keyring may open later.
            if (found is not null || !IsLocked(name)) _known[name] = found;
            return found;
        }
    }

    private string? Load(string name)
    {
        try
        {
            string? text;
            if (OperatingSystem.IsLinux() && UsesKeyring) text = Business.LinuxApp.ReadSecret(Service, name);
            else if (UsesKeychain) text = RunSecurity($"find-generic-password -a {name} -s {Service} -w\n").Trim();
            else if (!File.Exists(FileOf(name))) return null;
            else text = OperatingSystem.IsWindows() ? Unprotect(File.ReadAllBytes(FileOf(name))) : File.ReadAllText(FileOf(name));
            return string.IsNullOrEmpty(text) ? null : Encoding.UTF8.GetString(Convert.FromBase64String(text));
        }
        // Another user or a restored disk: the person signs in again.
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    /// <summary>Linux: it is there, but in a closed keyring: a computer that signs in without a password has one. Never asks for its password.</summary>
    public bool IsLocked(string name) => OperatingSystem.IsLinux() && UsesKeyring && Business.LinuxApp.IsSecretLocked(Service, name);

    public void Delete(string name)
    {
        lock (_gate)
        {
            if (OperatingSystem.IsLinux() && UsesKeyring) Business.LinuxApp.DeleteSecret(Service, name);
            else if (UsesKeychain) RunSecurity($"delete-generic-password -a {name} -s {Service}\n");
            else File.Delete(FileOf(name));
            _known[name] = null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Protect(string text) => ProtectedData.Protect(Encoding.UTF8.GetBytes(text), Entropy, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static string Unprotect(byte[] data) => Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser));

    private static string RunSecurity(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("/usr/bin/security", "-i") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })
            ?? throw new IOException("The keychain could not be opened.");
        process.StandardInput.Write(command);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        error.Wait();
        return output;
    }
}
