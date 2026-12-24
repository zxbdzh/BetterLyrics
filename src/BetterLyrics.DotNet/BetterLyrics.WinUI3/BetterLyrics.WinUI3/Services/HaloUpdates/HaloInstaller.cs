using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloUpdates;

internal static class HaloInstaller
{
    // 仅执行系统自带的固定命令。路径和校验值通过环境变量传入，不把网络数据拼成脚本。
    private const string Verify = """
        $ErrorActionPreference = 'Stop'
        $env:PSModulePath = "$PSHOME\Modules"
        $file = $env:BL_MSIX
        $lock = [IO.File]::OpenRead($file)
        try {
            $sha = [Security.Cryptography.SHA256]::Create()
            if ([BitConverter]::ToString($sha.ComputeHash($lock)).Replace('-','') -ne $env:BL_SHA) { throw 'digest' }
            $signature = Get-AuthenticodeSignature -LiteralPath $file
            if ($signature.Status -ne 'Valid' -or
                [BitConverter]::ToString($sha.ComputeHash($signature.SignerCertificate.RawData)).Replace('-','') -ne $env:BL_CERT) { throw 'signature' }
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($file)
            try {
                $xml = New-Object Xml.XmlDocument
                $xml.XmlResolver = $null
                $xml.Load($zip.GetEntry('AppxManifest.xml').Open())
                $id = $xml.Package.Identity
                if ($id.Name -ne $env:BL_NAME -or $id.Publisher -ne $env:BL_PUBLISHER -or
                    $id.ProcessorArchitecture -ne 'x64' -or $id.Version -ne $env:BL_VERSION) { throw 'identity' }
            } finally { $zip.Dispose() }
        """ + "\n";

    // 退出前只启动交接进程。等待主进程结束，再持有只读锁重新验包，避免下载后被替换。
    private const string Install = """
        $ErrorActionPreference = 'Stop'
        try {
            $parent = Get-Process -Id $env:BL_PID -ErrorAction SilentlyContinue
            if ($parent -and !$parent.WaitForExit(60000)) { throw 'exit timeout' }
        """ + "\n" + Verify + """
            Add-AppxPackage -Path ([Management.Automation.WildcardPattern]::Escape($file)) -DeferRegistrationWhenPackagesAreInUse
            } finally { $lock.Dispose() }
        } catch {
            [IO.File]::WriteAllText($env:BL_ERROR, $env:BL_VERSION)
            exit 1
        }
        """;

    internal static Process Start(HaloRelease release, string path, bool install)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WorkingDirectory = Environment.SystemDirectory,
            ArgumentList = { "-NoLogo", "-NonInteractive", "-NoProfile", "-Command",
                install ? Install : Verify + "} finally { $lock.Dispose() }" }
        };
        info.Environment["BL_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        info.Environment["BL_MSIX"] = path;
        info.Environment["BL_SHA"] = release.Sha256;
        info.Environment["BL_CERT"] = HaloRelease.Certificate;
        info.Environment["BL_NAME"] = HaloRelease.Package;
        info.Environment["BL_PUBLISHER"] = HaloRelease.Publisher;
        info.Environment["BL_VERSION"] = release.Version.ToString();
        info.Environment["BL_ERROR"] = Path.Combine(Path.GetDirectoryName(path)!, "failed");
        return Process.Start(info) ?? throw new InvalidOperationException("无法启动 Windows 安装程序");
    }

    internal static async Task VerifyAsync(HaloRelease release, string path, CancellationToken token)
    {
        using var process = Start(release, path, false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw;
        }
        if (process.ExitCode != 0) throw new InvalidDataException("签名或安装包身份验证失败，已拦截更新");
    }
}
