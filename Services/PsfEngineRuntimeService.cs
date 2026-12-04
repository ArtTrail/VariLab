using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

public sealed record PsfEngineRuntime(string PythonExePath, string ScriptPath);

/// <summary>
/// Resolves whether the PSF-fit engine is ready to run: an isolated venv (fixed location,
/// %AppData%\VariLab\pyenv — one venv total, unlike TransitLab's per-EXOTIC-environment
/// venvs, since there's no "stable vs pre-release" concept for a script that ships with the
/// app itself) with astropy/photutils actually importable, plus the bundled psf_engine.py
/// script sitting next to the running executable.
/// </summary>
public static class PsfEngineRuntimeService
{
    public static string VenvDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VariLab", "pyenv");

    public static string VenvPythonExe => PsfEngineInstallService.GetVenvPythonExe(VenvDir);

    public static string ScriptPath =>
        Path.Combine(AppContext.BaseDirectory, "PsfEngine", "psf_engine.py");

    public static string RequirementsPath =>
        Path.Combine(AppContext.BaseDirectory, "PsfEngine", "requirements.txt");

    /// <summary>Returns the runtime if the venv exists and astropy/photutils import
    /// cleanly, or null if setup hasn't happened (or needs to be redone) yet.</summary>
    public static async Task<PsfEngineRuntime?> ResolveAsync(CancellationToken ct = default)
    {
        if (!File.Exists(ScriptPath)) return null;
        if (!File.Exists(VenvPythonExe)) return null;
        if (!await PsfEngineInstallService.CanRunPsfEngineAsync(VenvPythonExe, ct)) return null;
        return new PsfEngineRuntime(VenvPythonExe, ScriptPath);
    }

    /// <summary>Locates the venv's own certifi CA bundle (installed as a dependency of
    /// requests/astroquery). Confirmed necessary on macOS: this venv's base interpreter is a
    /// python.org install (see PsfEngineInstallService's candidate paths), whose `ssl` module
    /// defaults to a CA file under /Library/Frameworks/Python.framework/.../etc/openssl/ that
    /// only exists if someone has manually run that Python's "Install Certificates.command" —
    /// never true for a venv created purely to run this bundled engine. Any code path that
    /// builds its own SSLContext without an explicit cafile (confirmed: astroquery's Gaia TAP
    /// client, used by psf_engine.py's target-neighbor lookup) then fails every single time
    /// with "self-signed certificate in certificate chain", even though the venv's own certifi
    /// package (which `requests` already uses correctly) has a perfectly valid bundle sitting
    /// right there. Setting SSL_CERT_FILE on the subprocess's environment fixes it for every
    /// such path at once, rather than chasing each library's own SSL configuration.</summary>
    public static string? FindCertifiCacertPath()
    {
        var siteLibDirs = OperatingSystem.IsWindows()
            ? new[] { Path.Combine(VenvDir, "Lib", "site-packages") }
            : Directory.Exists(Path.Combine(VenvDir, "lib"))
                ? Directory.GetDirectories(Path.Combine(VenvDir, "lib"), "python3.*")
                    .Select(d => Path.Combine(d, "site-packages"))
                    .ToArray()
                : Array.Empty<string>();

        foreach (var dir in siteLibDirs)
        {
            var cacert = Path.Combine(dir, "certifi", "cacert.pem");
            if (File.Exists(cacert)) return cacert;
        }
        return null;
    }
}
