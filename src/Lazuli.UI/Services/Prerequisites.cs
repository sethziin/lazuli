using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Lazuli.UI.Services;

/// <summary>
/// Confere, antes de abrir a interface, o que o app precisa e o Windows pode não ter:
///  • Windows 10 (1607) ou mais novo;
///  • Microsoft Visual C++ Runtime (usado pelo desenho de tela, Skia): se faltar, oferece baixar e instalar o oficial da Microsoft.
/// O .NET não entra aqui: o exe já leva o runtime dentro (self-contained).
/// Roda antes do Avalonia porque, sem o VC++ Runtime, a janela nem consegue abrir. As caixas são do próprio Windows (MessageBox).
/// </summary>
internal static class Prerequisites
{
    private const string VcUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe";
    private const uint MB_YESNO = 0x4, MB_OK = 0x0, MB_ICONINFO = 0x40, MB_ICONERROR = 0x10, MB_ICONQUESTION = 0x20, IDYES = 6;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint hwnd, string text, string caption, uint type);

    private static bool Test => Environment.GetEnvironmentVariable("LAZULI_PREREQ_TEST") == "1";

    /// <summary>true = pode abrir o app; false = o chamador deve sair.</summary>
    public static bool EnsureReady()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return true;
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                Box("This Lazuli build requires Windows x64.", MB_OK | MB_ICONERROR);
                return false;
            }
            if (Environment.OSVersion.Version.Build < 14393)
            {
                Box("Lazuli needs Windows 10 (version 1607) or newer.", MB_OK | MB_ICONERROR);
                return false;
            }
            if (VcInstalled() && !Test) return true;
            return InstallVc();
        }
        catch (Exception ex) { CrashLog.Write("prerequisites", ex); Done("Couldn't check the required components. Check the error log or install the Microsoft Visual C++ Runtime manually.", false); return false; }
    }

    private static bool VcInstalled()
    {
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        return new[] { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll" }.All(f =>
        {
            var path = Path.Combine(sys, f);
            if (!File.Exists(path)) return false;
            var version = FileVersionInfo.GetVersionInfo(path);
            // A stale or non-runtime file must not count as an installed VC++ v14 component.
            return version.FileMajorPart >= 14 && version.FileMinorPart >= 0;
        });
    }

    private static bool InstallVc()
    {
        if (!Test && Box("Lazuli needs the Microsoft Visual C++ Runtime, a free component from Microsoft.\n\nDownload and install it now?\n(Windows will ask for permission.)",
                MB_YESNO | MB_ICONQUESTION) != IDYES) return false;

        var file = Path.Combine(Path.GetTempPath(), $"Lazuli-vc_redist-{Guid.NewGuid():N}.x64.exe");
        try
        {
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Lazuli");
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                DownloadVcAsync(http, file, timeout.Token).GetAwaiter().GetResult();
            }

            // só roda se for mesmo da Microsoft: assinatura Authenticode válida E assinante "Microsoft Corporation"
            if (!IsSignedByMicrosoft(file, out var why))
            {
                TryDelete(file);
                Done($"The download didn't pass the safety check ({why}), so it was not run.\n\nInstall it manually from:\n{VcUrl}", false);
                return false;
            }
            if (Test) { TryDelete(file); Done("TEST OK: downloaded and verified (not installed).", true); return false; }

            var psi = new ProcessStartInfo(file) { UseShellExecute = true, Verb = "runas" };
            psi.ArgumentList.Add("/install"); psi.ArgumentList.Add("/quiet"); psi.ArgumentList.Add("/norestart");
            using var p = Process.Start(psi);
            if (p is null || !p.WaitForExit(10 * 60 * 1000))
            {
                Done("The Microsoft installer hasn't finished. Check its Windows installation window before trying again.", false);
                return false;
            }
            TryDelete(file);
            // 0 = ok · 3010 = ok, pede reiniciar · 1638 = já há uma versão igual ou mais nova
            if (p is not null && p.ExitCode is 0 or 3010 or 1638 && VcInstalled()) return true;
            Done($"The Visual C++ Runtime wasn't installed (code {p?.ExitCode}).\n\nInstall it manually from:\n{VcUrl}\n\nThen open Lazuli again.", false);
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // recusou o pedido de permissão do Windows
            TryDelete(file);
            Done($"The installation was cancelled.\n\nLazuli can't open without the Visual C++ Runtime. You can install it from:\n{VcUrl}", false);
            return false;
        }
        catch (OperationCanceledException)
        {
            Done("The Visual C++ download timed out. Check your connection and try again.", false);
            return false;
        }
        catch (Exception ex)
        {
            CrashLog.Write("prerequisite installation", ex);
            TryDelete(file);
            Done($"Couldn't download the Visual C++ Runtime. Check your internet connection.\n\nYou can also install it manually from:\n{VcUrl}", false);
            return false;
        }
        finally { TryDelete(file); }
    }

    internal static async Task DownloadVcAsync(HttpClient http, string file, CancellationToken ct)
    {
        var ownsFile = false;
        try
        {
            const long limit = 64L * 1024 * 1024;
            using var response = await http.GetAsync(VcUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("The prerequisite download is too large.");
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            ownsFile = true;
            var buffer = new byte[81920]; long total = 0; int count;
            while ((count = await input.ReadAsync(buffer, ct)) > 0)
            {
                total += count;
                if (total > limit) throw new InvalidDataException("The prerequisite download is too large.");
                await output.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            if (total == 0 || response.Content.Headers.ContentLength is { } expected && expected != total)
                throw new InvalidDataException("The prerequisite download is incomplete.");
        }
        catch { if (ownsFile) TryDelete(file); throw; }
    }

    // ---------- assinatura ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo { public uint cbStruct; public string pcwszFilePath; public nint hFile; public nint pgKnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct; public nint pPolicyCallbackData, pSIPClientData;
        public uint dwUIChoice, fdwRevocationChecks, dwUnionChoice;
        public nint pFile; public uint dwStateAction; public nint hWVTStateData; public nint pwszURLReference;
        public uint dwProvFlags, dwUIContext;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(nint hwnd, ref Guid action, ref WinTrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, uint signerIndex, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, uint certificateIndex);

    // Only the leading fields are needed; all pointers are owned by WinVerifyTrust's state.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate { public uint cbStruct; public nint pCert; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertificateContext { public uint encoding; public nint encoded; public uint encodedSize; public nint store; }

    internal static bool IsSignedByMicrosoft(string path, out string why)
    {
        why = "";
        if (!OperatingSystem.IsWindows()) { why = "Authenticode verification requires Windows"; return false; }
        var fi = new WinTrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = path };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        var data = new WinTrustData
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
            dwUIChoice = 2,            // WTD_UI_NONE
            fdwRevocationChecks = 0,
            dwUnionChoice = 1,         // WTD_CHOICE_FILE
            pFile = pFile,
            dwStateAction = 1,         // WTD_STATEACTION_VERIFY: retains the validated signer
            dwProvFlags = 0x00001010,  // WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL
        };
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        var marshalled = false;
        try
        {
            Marshal.StructureToPtr(fi, pFile, false);
            marshalled = true;
            var rc = WinVerifyTrust(nint.Zero, ref action, ref data);
            if (rc != 0) { why = $"invalid signature 0x{rc:X}"; return false; }

            var provider = WTHelperProvDataFromStateData(data.hWVTStateData);
            var signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            var certificate = signer == 0 ? 0 : WTHelperGetProvCertFromChain(signer, 0);
            if (certificate == 0) { why = "validated signer has no certificate"; return false; }
            var contextPointer = Marshal.PtrToStructure<ProviderCertificate>(certificate).pCert;
            if (contextPointer == 0) { why = "validated signer has no certificate context"; return false; }
            var context = Marshal.PtrToStructure<CertificateContext>(contextPointer);
            if (context.encoded == 0 || context.encodedSize is 0 or > 1024 * 1024) { why = "invalid signer certificate"; return false; }
            var encoded = new byte[(int)context.encodedSize];
            Marshal.Copy(context.encoded, encoded, 0, encoded.Length);
            using var cert = X509CertificateLoader.LoadCertificate(encoded);
            var microsoft = cert.SubjectName.EnumerateRelativeDistinguishedNames()
                .Any(rdn => !rdn.HasMultipleElements && rdn.GetSingleElementType().Value == "2.5.4.10"
                    && string.Equals(rdn.GetSingleElementValue(), "Microsoft Corporation", StringComparison.OrdinalIgnoreCase));
            if (!microsoft) { why = "not signed by Microsoft"; return false; }
            return true;
        }
        finally
        {
            try
            {
                if (data.hWVTStateData != 0)
                {
                    data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                    WinVerifyTrust(nint.Zero, ref action, ref data);
                }
            }
            finally
            {
                if (marshalled) Marshal.DestroyStructure<WinTrustFileInfo>(pFile);
                Marshal.FreeHGlobal(pFile);
            }
        }
    }

    // ---------- util ----------

    private static int Box(string text, uint type) => MessageBoxW(0, text, "Lazuli", type);

    internal static void ShowStartupFailure(string text)
    {
        if (OperatingSystem.IsWindows() && !Test) Box(text, MB_OK | MB_ICONERROR);
        else Console.Error.WriteLine(text);
    }

    /// <summary>Em modo de teste grava o resultado num arquivo (sem caixa); no uso normal mostra a mensagem.</summary>
    private static void Done(string text, bool ok)
    {
        if (Test) { try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "lazuli-prereq-test.txt"), text); } catch { } return; }
        Box(text, MB_OK | (ok ? MB_ICONINFO : MB_ICONERROR));
    }

    private static void TryDelete(string f) { try { File.Delete(f); } catch { } }
}
