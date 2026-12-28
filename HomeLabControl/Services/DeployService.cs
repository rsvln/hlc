using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeLabControl.Models;
using Host = HomeLabControl.Models.Host;
using Renci.SshNet;
using SshConnectionInfo = Renci.SshNet.ConnectionInfo;

namespace HomeLabControl.Services;

/// <summary>Параметры деплоя/обновления агента.</summary>
public class AgentDeployRequest
{
    public string HostName { get; set; } = "";
    public string Ip { get; set; } = "";
    public int AgentPort { get; set; } = 8117;

    /// <summary>linux / windows</summary>
    public string Os { get; set; } = "linux";

    public string SshUser { get; set; } = "root";
    public int SshPort { get; set; } = 22;

    /// <summary>Пароль SSH — нужен только пока на хосте нет SSH-ключа HomeLabControl (первый деплой).</summary>
    public string? SshPassword { get; set; }

    public string ServiceName { get; set; } = DeployService.DefaultServiceName;
    public string InstallPath { get; set; } = "";

    /// <summary>Каталог со сборкой агента; пусто — сборка из образа (/app/agent/&lt;rid&gt;) или deploy.*.sourcePath.</summary>
    public string? SourcePath { get; set; }
}

public class DeployResult
{
    private readonly object _lock = new();
    private readonly List<string> _log = new();

    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;

    /// <summary>Общий результат (Update all): строки лога дублируются туда сразу, UI видит их по ходу.</summary>
    public DeployResult? Parent { get; init; }

    /// <summary>Снимок лога: деплой пишет из фонового потока, UI читает при отрисовке.</summary>
    public IReadOnlyList<string> Log
    {
        get
        {
            lock (_lock)
                return _log.ToList();
        }
    }

    public void AddLog(string line)
    {
        lock (_lock)
            _log.Add(line);
        Parent?.AddLog(line);
    }

    /// <summary>Заменить последнюю строку (прогресс загрузки), если она начинается с prefix; иначе добавить.</summary>
    public void SetProgress(string prefix, string line)
    {
        lock (_lock)
        {
            if (_log.Count > 0 && _log[^1].StartsWith(prefix, StringComparison.Ordinal))
                _log[^1] = line;
            else
                _log.Add(line);
        }
        Parent?.SetProgress(prefix, line);
    }

    /// <summary>Ключ API агента (показывается в UI).</summary>
    public string? ApiKey { get; set; }

    /// <summary>true — ключ сгенерирован в этот раз: агент теперь требует его, rest_command в HA нужно обновить.</summary>
    public bool KeyIsNew { get; set; }
}

/// <summary>
/// Деплой, обновление и удаление HomeLabControlAgent по SSH/SFTP.
/// Сборка заливается одним tar.gz и распаковывается на хосте (tar есть в Linux и Windows 10+).
/// </summary>
public class DeployService
{
    public const string AgentModule = "homeLabControlAgent";
    public const string DefaultServiceName = "homeLabControlAgent";

    private const string AgentLocalSettingsFile = "appsettings.Local.json";
    private const string PackageFileName = "_hlca_package.tar.gz";
    private const string HlcClientName = "homelabcontrol";

    /// <summary>Локальное состояние агента — не входит в пакет, чтобы деплой его не затирал.</summary>
    private static readonly string[] PreservedFiles = { "profiles.json", AgentLocalSettingsFile };

    private readonly ILogger<DeployService> _logger;
    private readonly HlcConfigService _configService;
    private readonly AgentStatusService _statusService;

    public DeployService(ILogger<DeployService> logger, HlcConfigService configService, AgentStatusService statusService)
    {
        _logger = logger;
        _configService = configService;
        _statusService = statusService;
    }

    // ─── Пути ─────────────────────────────────────────────────────────────────

    public static string Rid(string os) => IsWindows(os) ? "win-x64" : "linux-x64";

    private static bool IsWindows(string os) => os.Equals("windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>Сборка агента: вшитая в образ /app/agent/&lt;rid&gt;, иначе deploy.&lt;os&gt;.homeLabControlAgent.sourcePath.</summary>
    public string GetDefaultSourcePath(string os)
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "agent", Rid(os));
        return Directory.Exists(bundled) ? bundled : _configService.GetDeploySourcePath(AgentModule, os);
    }

    public string GetDefaultInstallPath(string os)
    {
        var configured = _configService.GetDeployInstallPath(AgentModule, os);
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;
        return IsWindows(os) ? @"C:\Program Files\HomeLabControlAgent" : "/srv/homeLabControlAgent";
    }

    private string GetExecutableName(string os)
    {
        var configured = _configService.GetDeployExecutableName(AgentModule, os);
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;
        return IsWindows(os) ? "HomeLabControlAgent.exe" : "HomeLabControlAgent";
    }

    /// <summary>Версия сборки агента, которую развернёт деплой (из HomeLabControlAgent.dll).</summary>
    public string? GetAvailableVersion(string os = "linux")
    {
        try
        {
            var dll = Path.Combine(GetDefaultSourcePath(os), "HomeLabControlAgent.dll");
            if (!File.Exists(dll))
                return null;

            var info = FileVersionInfo.GetVersionInfo(dll).ProductVersion;
            return info?.Split('+')[0];
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read available agent version");
            return null;
        }
    }

    // ─── SSH-ключ HomeLabControl ──────────────────────────────────────────────

    private string KeyPath => _configService.GetHlcConfig().Deploy.SshKeyPath;

    /// <summary>Публичный ключ HLC (создаётся при первом обращении).</summary>
    public string? GetPublicKey()
    {
        try
        {
            EnsureSshKey();
            return File.ReadAllText(KeyPath + ".pub").Trim();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "HLC SSH key is not available");
            return null;
        }
    }

    internal void EnsureSshKey()
    {
        if (File.Exists(KeyPath) && File.Exists(KeyPath + ".pub"))
            return;

        var directory = Path.GetDirectoryName(Path.GetFullPath(KeyPath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "ssh-keygen",
            ArgumentList = { "-t", "ed25519", "-N", "", "-C", "homelabcontrol-deploy", "-f", KeyPath, "-q" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start ssh-keygen");

        process.WaitForExit(15_000);
        if (process.ExitCode != 0 || !File.Exists(KeyPath))
            throw new InvalidOperationException($"ssh-keygen failed: {process.StandardError.ReadToEnd()}");

        _logger.LogInformation("Generated HLC deploy SSH key {Path}", KeyPath);
    }

    internal SshConnectionInfo CreateConnectionInfo(string ip, int port, string user, string? password)
    {
        var methods = new List<AuthenticationMethod>();

        if (File.Exists(KeyPath))
            methods.Add(new PrivateKeyAuthenticationMethod(user, new PrivateKeyFile(KeyPath)));

        if (!string.IsNullOrEmpty(password))
        {
            methods.Add(new PasswordAuthenticationMethod(user, password));

            var keyboard = new KeyboardInteractiveAuthenticationMethod(user);
            keyboard.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    if (prompt.Request.Contains("password", StringComparison.OrdinalIgnoreCase))
                        prompt.Response = password;
                }
            };
            methods.Add(keyboard);
        }

        if (methods.Count == 0)
            throw new InvalidOperationException("No SSH credentials: HLC SSH key is missing and no password given");

        return new SshConnectionInfo(ip, port, user, methods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    // ─── Deploy / Update ──────────────────────────────────────────────────────

    /// <summary>result — объект, в который пишется лог по ходу (UI показывает его живьём); null — новый.</summary>
    public async Task<DeployResult> DeployAsync(AgentDeployRequest req, DeployResult? result = null)
    {
        result ??= new DeployResult();
        var windows = IsWindows(req.Os);
        Func<Task<string>>? recover = null;

        try
        {
            Validate(req);

            var sourcePath = string.IsNullOrWhiteSpace(req.SourcePath) ? GetDefaultSourcePath(req.Os) : req.SourcePath;
            if (string.IsNullOrEmpty(sourcePath) || !Directory.Exists(sourcePath))
                throw new InvalidOperationException($"Agent build not found: {sourcePath}");

            var installPath = (string.IsNullOrWhiteSpace(req.InstallPath) ? GetDefaultInstallPath(req.Os) : req.InstallPath.Trim())
                .TrimEnd(windows ? '\\' : '/');
            var serviceName = string.IsNullOrWhiteSpace(req.ServiceName) ? DefaultServiceName : req.ServiceName.Trim();
            var executableName = GetExecutableName(req.Os);
            ValidateTarget(installPath, serviceName, executableName, windows);

            result.AddLog($"Source: {sourcePath} (agent v{GetAvailableVersion(req.Os) ?? "?"})");
            result.AddLog($"Target: {req.SshUser}@{req.Ip}:{req.SshPort} → {installPath} ({req.Os})");

            EnsureSshKey();
            var connection = CreateConnectionInfo(req.Ip, req.SshPort, req.SshUser, req.SshPassword);

            using var ssh = new SshClient(connection);
            await Task.Run(() => ssh.Connect());
            result.AddLog("SSH connected");

            // 1. Ключ HLC на хост — дальше обновления без пароля
            InstallHlcPublicKey(ssh, windows, result);

            // 2. Остановить службу (файлы заняты процессом)
            var wasRunning = windows
                ? RunPowerShell(ssh, $"$ErrorActionPreference='Stop'; $s=Get-CimInstance Win32_Service -Filter \"Name='{serviceName}'\"; " +
                    $"if ($s -and $s.PathName.Trim().Trim([char]34) -ne '{installPath}\\{executableName}') {{ throw 'Existing service path differs from installPath' }}; " +
                    "if ($s.State -eq 'Running') { 'HLCA_RUNNING' }", result, true).Contains("HLCA_RUNNING")
                : Run(ssh, $"if systemctl is-active --quiet {serviceName}; then echo HLCA_RUNNING; fi", result, true).Contains("HLCA_RUNNING");
            var hasBackup = false;
            async Task<string> Restore() => await RecoverAsync(hasBackup,
                restore => RollbackAsync(connection, windows, installPath, serviceName, result, restore),
                async () => (await WaitForAgentAsync(req.Ip, req.AgentPort, result))?.State == AgentState.Online);
            if (wasRunning) recover = Restore;
            if (windows)
            {
                // Процесс может пережить Stop-Service на несколько секунд и держать файлы — ждём, затем добиваем
                RunPowerShell(ssh, $"$ErrorActionPreference='Stop'; if (Get-Service -Name '{serviceName}' -ErrorAction SilentlyContinue) {{ Stop-Service -Name '{serviceName}' -Force }}; " +
                                   $"Get-Process ShutdownDialog -ErrorAction SilentlyContinue | Where-Object {{ $_.Path -like '{installPath}\\*' }} | Stop-Process -Force; " +
                                   $"for ($i = 0; $i -lt 10; $i++) {{ $p = Get-Process HomeLabControlAgent -ErrorAction SilentlyContinue | Where-Object {{ $_.Path -like '{installPath.TrimEnd('\\')}\\*' }}; if (-not $p) {{ break }}; Start-Sleep -Seconds 1 }}; " +
                                   "if ($p) { $p | Stop-Process -Force; Start-Sleep -Seconds 1 }", result, true);
                RunPowerShell(ssh, $"$ErrorActionPreference='Stop'; New-Item -ItemType Directory -Path '{installPath}' -Force | Out-Null", result, true);
            }
            else
            {
                if (wasRunning) Run(ssh, $"systemctl stop {serviceName}", result, true);
                Run(ssh, $"mkdir -p '{installPath}'", result, true);
            }

            // 2b. Копия текущей версии — для отката, если обновлённый агент не поднимется
            hasBackup = BackupCurrentVersion(ssh, windows, installPath, executableName, result);
            if (hasBackup) recover = Restore;
            else if (wasRunning) throw new InvalidOperationException("Running agent found but its installation could not be backed up. Check installPath.");

            // 3. Пакет: один архив вместо сотен файлов по SFTP
            var packagePath = CreatePackage(sourcePath, result);
            try
            {
                using var sftp = new SftpClient(connection);
                await Task.Run(() => sftp.Connect());

                var remoteDir = windows ? ToSftpPath(installPath) : installPath;
                var remotePackage = $"{remoteDir.TrimEnd('/')}/{PackageFileName}";

                // Прогресс загрузки — одна строка, обновляется каждые ~2 МБ (на медленном канале это минуты)
                var totalMb = new FileInfo(packagePath).Length / 1024.0 / 1024;
                var lastReported = 0UL;
                await using (var stream = File.OpenRead(packagePath))
                    await Task.Run(() => sftp.UploadFile(stream, remotePackage, true, uploaded =>
                    {
                        if (uploaded - lastReported < 2 * 1024 * 1024)
                            return;
                        lastReported = uploaded;
                        result.SetProgress("Uploading package", $"Uploading package: {uploaded / 1024.0 / 1024:0} of {totalMb:0} MB");
                    }));
                result.SetProgress("Uploading package", $"Uploaded package ({totalMb:0} MB)");

                // 4. Ключи API: appsettings.Local.json на агенте (+ HomeLabControl.yaml ниже)
                var agent = ProvisionApiKeys(sftp, remoteDir, req, result);
                agent.Os = req.Os.ToLowerInvariant();
                agent.InstallPath = installPath;
                agent.ServiceName = serviceName;
                agent.SshUser = req.SshUser;
                agent.SshPort = req.SshPort == 22 ? null : req.SshPort;

                // 5. Распаковка
                if (windows)
                {
                    var package = $@"{installPath.TrimEnd('\\')}\{PackageFileName}";
                    RunPowerShell(ssh, $"tar -xzf '{package}' -C '{installPath}'; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}; " +
                                       $"Remove-Item '{package}' -Force", result, throwOnError: true);
                }
                else
                {
                    Run(ssh, $"tar -xzf '{remotePackage}' -C '{installPath}' && rm -f '{remotePackage}' && chmod +x '{installPath}/{executableName}'",
                        result, throwOnError: true);
                }
                result.AddLog("Package extracted");

                // 6. Служба
                if (windows)
                    InstallWindowsService(ssh, serviceName, $@"{installPath.TrimEnd('\\')}\{executableName}", result);
                else
                    InstallSystemdService(ssh, serviceName, installPath, executableName, result);

                await _configService.UpsertAgentHostAsync(
                    string.IsNullOrWhiteSpace(req.HostName) ? req.Ip : req.HostName.Trim(), req.Ip, agent);
                result.AddLog("Host saved to HomeLabControl.yaml");
            }
            finally
            {
                File.Delete(packagePath);
            }

            ssh.Disconnect();

            // 7. Проверка: агент поднялся и принимает ключ
            var status = await WaitForAgentAsync(req.Ip, req.AgentPort, result);
            result.Success = status?.State == AgentState.Online;
            result.Message = result.Success
                ? $"Agent v{status!.Version} is running on {req.Ip}:{req.AgentPort}"
                : $"Deployed, but agent is not healthy yet: {status?.StateText ?? "no response"}";

            if (!result.Success && hasBackup)
                throw new InvalidOperationException(result.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent deploy to {Ip} failed", req.Ip);
            result.Success = false;
            result.Message = ex.Message;
            result.AddLog($"ERROR: {ex.Message}");
            if (recover != null)
            {
                var recovery = await recover();
                result.Message += " " + recovery;
                result.AddLog(recovery);
            }
        }

        return result;
    }

    /// <summary>Параметры обновления существующего хоста (из секции agent).</summary>
    public AgentDeployRequest CreateUpdateRequest(Host host)
    {
        var agent = host.Agent ?? new AgentSection();
        var os = agent.Os ?? "linux";
        return new AgentDeployRequest
        {
            HostName = host.Name,
            Ip = host.Ip,
            AgentPort = agent.Port,
            Os = os,
            SshUser = agent.SshUser ?? (IsWindows(os) ? "Administrator" : "root"),
            SshPort = agent.SshPort ?? 22,
            ServiceName = agent.ServiceName ?? DefaultServiceName,
            InstallPath = agent.InstallPath ?? GetDefaultInstallPath(os)
        };
    }

    private async Task<AgentStatus?> WaitForAgentAsync(string ip, int port, DeployResult result)
    {
        // До 60 с: первый запуск LibreHardwareMonitor на машине с многими дисками бывает долгим
        AgentStatus? status = null;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(2000);
            var host = _configService.FindHost(ip, port);
            if (host == null)
                break;

            status = await _statusService.RefreshAsync(host);
            if (status.State is AgentState.Online or AgentState.KeyRejected)
                break;
        }

        result.AddLog($"Agent status: {status?.StateText ?? "unknown"}{(status?.Version != null ? $", v{status.Version}" : "")}");
        return status;
    }

    // ─── Uninstall ────────────────────────────────────────────────────────────

    /// <summary>Удалить агент: по SSH (служба + файлы), если uninstallOnHost, и из конфига.</summary>
    public async Task<DeployResult> RemoveAsync(Host host, bool uninstallOnHost, string? sshPassword)
    {
        var result = new DeployResult();

        try
        {
            if (uninstallOnHost)
            {
                var req = CreateUpdateRequest(host);
                Validate(req);
                var exe = GetExecutableName(req.Os);
                ValidateTarget(req.InstallPath, req.ServiceName, exe, IsWindows(req.Os));
                var connection = CreateConnectionInfo(req.Ip, req.SshPort, req.SshUser, sshPassword);

                using var ssh = new SshClient(connection);
                await Task.Run(() => ssh.Connect());
                result.AddLog($"SSH connected to {req.Ip}");

                if (IsWindows(req.Os))
                {
                    RunPowerShell(ssh, "$ErrorActionPreference='Stop'; " +
                        $"$dir=Get-Item -LiteralPath '{req.InstallPath}'; $exe=Join-Path $dir.FullName '{exe}'; " +
                        "for ($p=$dir; $p; $p=$p.Parent) { if ($p.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Indirect path' } }; " +
                        $"$s=Get-CimInstance Win32_Service -Filter \"Name='{req.ServiceName}'\"; " +
                        "if (!$s -or $s.PathName.Trim().Trim([char]34) -ne $exe -or !(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Agent path mismatch' }; " +
                        $"Stop-Service -Name '{req.ServiceName}' -Force; sc.exe delete '{req.ServiceName}' | Out-Null; " +
                        "if ($LASTEXITCODE) { throw 'Service removal failed' }; " +
                        $"if (Get-CimInstance Win32_Service -Filter \"Name='{req.ServiceName}'\") {{ throw 'Service still registered' }}; " +
                        "Remove-Item -LiteralPath $dir.FullName -Recurse -Force", result, true);
                }
                else
                {
                    Run(ssh, $"test \"$(realpath '{req.InstallPath}')\" = '{req.InstallPath}' && test -f '{req.InstallPath}/{exe}' && " +
                             $"grep -Fxq 'ExecStart={req.InstallPath}/{exe}' /etc/systemd/system/{req.ServiceName}.service && " +
                             $"systemctl disable --now {req.ServiceName} && " +
                             $"rm /etc/systemd/system/{req.ServiceName}.service && systemctl daemon-reload && " +
                             $"test \"$(systemctl show -p LoadState --value {req.ServiceName})\" = not-found && rm -rf '{req.InstallPath}'", result, true);
                }

                ssh.Disconnect();
                result.AddLog("Agent service and files removed from host");
            }

            await _configService.RemoveAgentAsync(host.Ip, host.Port);
            _statusService.Forget(host);
            result.AddLog("Agent removed from HomeLabControl.yaml");
            result.Success = true;
            result.Message = $"Agent removed from {host.Name}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent removal from {Ip} failed", host.Ip);
            result.Success = false;
            result.Message = ex.Message;
            result.AddLog($"ERROR: {ex.Message}");
        }

        return result;
    }

    // ─── Проверка и откат ─────────────────────────────────────────────────────

    private static readonly System.Text.RegularExpressions.Regex HostRx = new(@"^[A-Za-z0-9.\-]+$");
    private static readonly System.Text.RegularExpressions.Regex ServiceRx = new(@"^[A-Za-z0-9_.\-]+$");
    private static readonly System.Text.RegularExpressions.Regex UserRx = new(@"^[A-Za-z0-9_.@\\\-]+$");
    private static readonly System.Text.RegularExpressions.Regex LinuxPathRx = new(@"^/[A-Za-z0-9_.\-/]+$");
    private static readonly System.Text.RegularExpressions.Regex WindowsPathRx = new(@"^[A-Za-z]:\\[A-Za-z0-9_.\- \\]*$");

    /// <summary>
    /// Значения из формы и конфига подставляются в команды оболочки — принимаем только безопасные символы
    /// (без кавычек, $, ;, | и т.п.).
    /// </summary>
    private static void Validate(AgentDeployRequest req)
    {
        var windows = IsWindows(req.Os);
        if (!windows && !req.Os.Equals("linux", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Unknown OS '{req.Os}'");
        if (string.IsNullOrWhiteSpace(req.Ip) || !HostRx.IsMatch(req.Ip.Trim()))
            throw new ArgumentException("IP / host name may contain only letters, digits, '.' and '-'");
        if (req.AgentPort is < 1 or > 65535 || req.SshPort is < 1 or > 65535)
            throw new ArgumentException("Port must be 1..65535");
        if (!UserRx.IsMatch(req.SshUser ?? ""))
            throw new ArgumentException("SSH user may contain only letters, digits and _ . @ \\ -");
        if (!string.IsNullOrWhiteSpace(req.ServiceName) && !ServiceRx.IsMatch(req.ServiceName.Trim()))
            throw new ArgumentException("Service name may contain only letters, digits and _ . -");
        if (!string.IsNullOrWhiteSpace(req.InstallPath) &&
            !(windows ? WindowsPathRx : LinuxPathRx).IsMatch(req.InstallPath.Trim()))
            throw new ArgumentException(windows
                ? @"Install path must look like D:\apps\homeLabControlAgent (letters, digits, _ . - space)"
                : "Install path must be absolute, e.g. /srv/homeLabControlAgent (letters, digits, _ . - /)");
        if (req.HostName?.Any(char.IsControl) == true || req.HostName?.Length > 64)
            throw new ArgumentException("Invalid host name");
    }

    internal static void ValidateTarget(string path, string service, string exe, bool windows)
    {
        if (!(windows ? WindowsPathRx : LinuxPathRx).IsMatch(path) ||
            !ServiceRx.IsMatch(service) || !ServiceRx.IsMatch(exe) ||
            service.StartsWith('-') || service is "." or ".." || exe is "." or ".." ||
            path.Any(char.IsControl) || service.Any(char.IsControl) || exe.Any(char.IsControl))
            throw new ArgumentException("Invalid agent target");
        var parts = path[(windows ? 3 : 1)..].Split(windows ? '\\' : '/');
        if (parts.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or ".." ||
            windows && (p.EndsWith('.') || p.EndsWith(' '))) ||
            parts.Length == 1 && !parts[0].Contains("hlc", StringComparison.OrdinalIgnoreCase) &&
            !parts[0].Contains("homelab", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A dedicated agent directory is required");
    }

    internal static async Task<string> RecoverAsync(bool backup, Func<bool, Task> recover, Func<Task<bool>> healthy)
    {
        try
        {
            await recover(backup);
            if (!await healthy()) return "Recovery unconfirmed: agent health check failed.";
            return backup ? "Previous version restored and online." : "Existing service restarted and online.";
        }
        catch (Exception ex) { return $"Recovery failed: {ex.Message}"; }
    }

    private static string PrevPath(string installPath, bool windows)
        => (windows ? installPath.TrimEnd('\\') : installPath.TrimEnd('/')) + ".prev";

    /// <summary>Копия установленной версии в &lt;installPath&gt;.prev. false — агент ещё не установлен.</summary>
    private static bool BackupCurrentVersion(SshClient ssh, bool windows, string installPath, string executableName, DeployResult result)
    {
        var prev = PrevPath(installPath, windows);
        string output;

        if (windows)
        {
            output = RunPowerShell(ssh,
                $"$ErrorActionPreference='Stop'; if (Test-Path '{installPath.TrimEnd('\\')}\\{executableName}') {{ " +
                $"if (Test-Path '{prev}') {{ if (!(Test-Path '{prev}\\{executableName}' -PathType Leaf)) {{ throw 'Unknown backup directory' }}; Remove-Item '{prev}' -Recurse -Force }}; " +
                $"Copy-Item '{installPath}' '{prev}' -Recurse; 'HLCA_BACKUP_OK' }}",
                result, throwOnError: true);
        }
        else
        {
            output = Run(ssh,
                $"if [ -f '{installPath}/{executableName}' ]; then ( [ ! -e '{prev}' ] || [ -f '{prev}/{executableName}' ] ) && rm -rf '{prev}' && cp -a '{installPath}' '{prev}' && echo HLCA_BACKUP_OK; fi",
                result, throwOnError: true);
        }

        var ok = output.Contains("HLCA_BACKUP_OK");
        result.AddLog(ok ? $"Previous version saved to {prev}" : "No previous version (first install)");
        return ok;
    }

    private async Task RollbackAsync(Renci.SshNet.ConnectionInfo connection, bool windows, string installPath, string serviceName, DeployResult result, bool restoreFiles)
    {
        result.AddLog(restoreFiles ? "Restoring previous agent" : "Restarting existing service");
        var prev = PrevPath(installPath, windows);

        using var ssh = new SshClient(connection);
        await Task.Run(() => ssh.Connect());

        if (restoreFiles && windows)
        {
            RunPowerShell(ssh,
                $"$ErrorActionPreference='Stop'; if (!(Test-Path '{prev}' -PathType Container)) {{ throw 'Missing backup' }}; Stop-Service -Name '{serviceName}' -Force; " +
                $"for ($i = 0; $i -lt 10; $i++) {{ $p = Get-Process HomeLabControlAgent, ShutdownDialog -ErrorAction SilentlyContinue | Where-Object {{ $_.Path -like '{installPath.TrimEnd('\\')}\\*' }}; if (-not $p) {{ break }}; Start-Sleep -Seconds 1 }}; " +
                "if ($p) { $p | Stop-Process -Force; Start-Sleep -Seconds 1 }; " +
                $"for ($i = 0; $i -lt 5 -and (Test-Path '{installPath}'); $i++) {{ Remove-Item '{installPath}' -Recurse -Force -ErrorAction SilentlyContinue; if (Test-Path '{installPath}') {{ Start-Sleep -Seconds 2 }} }}; " +
                $"if (Test-Path '{installPath}') {{ 'ROLLBACK FAILED: {installPath} is locked, previous version kept in {prev}'; exit 1 }}; " +
                $"Copy-Item -LiteralPath '{prev}' -Destination '{installPath}' -Recurse", result, true);
        }
        else if (restoreFiles)
        {
            Run(ssh, $"test -d '{prev}' && systemctl stop {serviceName} && rm -rf '{installPath}' && cp -a '{prev}' '{installPath}'", result, true);
        }

        if (windows)
            RunPowerShell(ssh, $"$ErrorActionPreference='Stop'; Start-Service -Name '{serviceName}'; " +
                $"(Get-Service -Name '{serviceName}').WaitForStatus('Running',[TimeSpan]::FromSeconds(60))", result, true);
        else
            Run(ssh, $"systemctl start {serviceName} && systemctl is-active {serviceName}", result, true);

        ssh.Disconnect();
    }

    // ─── Шаги деплоя ──────────────────────────────────────────────────────────

    private void InstallHlcPublicKey(SshClient ssh, bool windows, DeployResult result)
    {
        var publicKey = File.ReadAllText(KeyPath + ".pub").Trim();

        if (windows)
        {
            // Для администраторов OpenSSH на Windows читает только administrators_authorized_keys,
            // и только если права на файл есть лишь у Administrators (S-1-5-32-544) и SYSTEM (S-1-5-18)
            RunPowerShell(ssh,
                "$f = \"$env:ProgramData\\ssh\\administrators_authorized_keys\"; " +
                $"$k = '{publicKey}'; " +
                "if (!(Test-Path $f) -or !(Select-String -Path $f -SimpleMatch $k -Quiet)) { Add-Content -Path $f -Value $k -Encoding ascii }; " +
                "icacls $f /inheritance:r /grant '*S-1-5-32-544:F' /grant '*S-1-5-18:F' | Out-Null",
                result);
        }
        else
        {
            Run(ssh,
                "mkdir -p ~/.ssh && chmod 700 ~/.ssh && touch ~/.ssh/authorized_keys && " +
                $"(grep -qxF '{publicKey}' ~/.ssh/authorized_keys || echo '{publicKey}' >> ~/.ssh/authorized_keys) && " +
                "chmod 600 ~/.ssh/authorized_keys",
                result);
        }

        result.AddLog("HLC SSH key installed on host (next updates need no password)");
    }

    private static void InstallSystemdService(SshClient ssh, string serviceName, string installPath, string executableName, DeployResult result)
    {
        var unit = $@"[Unit]
Description=HomeLab Control Agent
After=network-online.target
Wants=network-online.target

[Service]
Type=notify
WorkingDirectory={installPath}
ExecStart={installPath}/{executableName}
Restart=always
RestartSec=10

[Install]
WantedBy=multi-user.target
";
        // Многострочный литерал берёт переводы строк из исходника (в git на Windows — CRLF),
        // а \r в unit-файле ломает systemd (WorkingDirectory=/path\r) — всегда LF
        unit = unit.Replace("\r\n", "\n");
        Run(ssh, $"cat > /etc/systemd/system/{serviceName}.service <<'HLCA_UNIT'\n{unit}HLCA_UNIT", result, throwOnError: true);
        Run(ssh, $"systemctl daemon-reload && systemctl enable {serviceName} && systemctl restart {serviceName}", result, throwOnError: true);
        Run(ssh, $"systemctl is-active {serviceName}", result, true);
    }

    private static void InstallWindowsService(SshClient ssh, string serviceName, string executablePath, DeployResult result)
    {
        // sc.exe требует пробел после "binPath=", "start=" и т.п.
        RunPowerShell(ssh,
            $"$ErrorActionPreference='Stop'; $image=[char]34+'{executablePath}'+[char]34; " +
            $"$svc=Get-CimInstance Win32_Service -Filter \"Name='{serviceName}'\"; if ($svc) {{ " +
            "  $r=Invoke-CimMethod -InputObject $svc -MethodName Change -Arguments @{PathName=$image;StartMode='Automatic'}; if ($r.ReturnValue) { throw 'Service change failed' } " +
            "} else { " +
            $"  New-Service -Name '{serviceName}' -BinaryPathName $image -StartupType Automatic -DisplayName 'HomeLab Control Agent' | Out-Null " +
            "}; " +
            $"sc.exe failure '{serviceName}' reset= 86400 actions= restart/10000/restart/10000/restart/10000 | Out-Null; " +
            "if ($LASTEXITCODE) { throw 'Service recovery settings failed' }; " +
            $"Start-Service -Name '{serviceName}'; (Get-Service -Name '{serviceName}').WaitForStatus('Running',[TimeSpan]::FromSeconds(60))",
            result, throwOnError: true);
    }

    /// <summary>
    /// Ключ API — свой для каждого хоста, один на HLC и Home Assistant (клиент homelabcontrol в appsettings.Local.json).
    /// Приоритет: уже прописан на агенте → из HomeLabControl.yaml → новый случайный,
    /// поэтому повторный деплой не меняет ключ и не ломает настроенный HA.
    /// Другие ключи агента (например, homeassistant от прежних версий) не трогаются.
    /// </summary>
    private AgentSection ProvisionApiKeys(SftpClient sftp, string remoteDir, AgentDeployRequest req, DeployResult result)
    {
        var remotePath = $"{remoteDir.TrimEnd('/')}/{AgentLocalSettingsFile}";

        JsonObject root = new();
        if (sftp.Exists(remotePath))
        {
            try
            {
                root = JsonNode.Parse(sftp.ReadAllText(remotePath),
                    documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                    as JsonObject ?? new JsonObject();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"{AgentLocalSettingsFile} on target is not valid JSON, fix or delete it: {ex.Message}", ex);
            }
        }

        if (root["Auth"] is not JsonObject auth)
            root["Auth"] = auth = new JsonObject();
        if (auth["ApiKeys"] is not JsonObject apiKeys)
            auth["ApiKeys"] = apiKeys = new JsonObject();

        var existing = _configService.FindHost(req.Ip, req.AgentPort)?.Agent;

        var key = PickKey(apiKeys, HlcClientName, existing?.ApiKey, result, out var isNew);
        apiKeys[HlcClientName] = key;

        // Порт агента, если отличается от стандартного
        if (req.AgentPort != 8117)
            root["ServicePort"] = req.AgentPort;

        sftp.WriteAllText(remotePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        result.AddLog($"API key written to {AgentLocalSettingsFile}");

        result.ApiKey = key;
        result.KeyIsNew = isNew;
        if (isNew)
            result.AddLog("WARNING: new API key — add header 'X-Api-Key' to rest_command in HA, otherwise its calls get 401");

        return new AgentSection
        {
            Port = req.AgentPort,
            ApiKey = key
        };
    }

    private static string PickKey(JsonObject apiKeys, string client, string? configKey, DeployResult result, out bool isNew)
    {
        isNew = false;

        var remoteKey = apiKeys[client]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(remoteKey))
        {
            result.AddLog($"Key '{client}': kept existing from host");
            return remoteKey;
        }

        if (!string.IsNullOrWhiteSpace(configKey))
        {
            result.AddLog($"Key '{client}': taken from HomeLabControl.yaml");
            return configKey;
        }

        isNew = true;
        result.AddLog($"Key '{client}': generated new");
        return HlcConfigService.GenerateApiKey();
    }

    private static string CreatePackage(string sourcePath, DeployResult result)
    {
        var packagePath = Path.Combine(Path.GetTempPath(), $"hlca-{Guid.NewGuid():N}.tar.gz");
        var count = 0;

        using (var file = File.Create(packagePath))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
        {
            foreach (var path in Directory.GetFiles(sourcePath, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourcePath, path).Replace('\\', '/');
                if (PreservedFiles.Contains(relative, StringComparer.OrdinalIgnoreCase))
                    continue;

                tar.WriteEntry(path, relative);
                count++;
            }
        }

        result.AddLog($"Package: {count} files");
        return packagePath;
    }

    // ─── SSH helpers ──────────────────────────────────────────────────────────

    private static string ToSftpPath(string windowsPath)
    {
        if (windowsPath.Length >= 2 && char.IsLetter(windowsPath[0]) && windowsPath[1] == ':')
            return $"/{char.ToUpperInvariant(windowsPath[0])}:{windowsPath[2..].Replace('\\', '/')}";
        return windowsPath.Replace('\\', '/');
    }

    /// <summary>Любая команда деплоя дольше этого — зависла (распаковка ~150 МБ укладывается с запасом).</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(3);

    internal static string Run(SshClient client, string command, DeployResult result, bool throwOnError = false)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = CommandTimeout;
        var output = cmd.Execute();

        var shown = command.Contains("HLCA_UNIT") ? command[..command.IndexOf('\n')] + " ..." : command;
        result.AddLog($"> {shown}");
        if (!string.IsNullOrWhiteSpace(output))
            result.AddLog(output.TrimEnd());
        if (!string.IsNullOrWhiteSpace(cmd.Error))
            result.AddLog($"STDERR: {cmd.Error.TrimEnd()}");

        if (throwOnError && cmd.ExitStatus != 0)
            throw new InvalidOperationException($"Command failed (exit {cmd.ExitStatus}): {shown}");

        return output;
    }

    /// <summary>PowerShell через -EncodedCommand: без проблем с кавычками cmd.exe → powershell.</summary>
    private static string RunPowerShell(SshClient client, string script, DeployResult result, bool throwOnError = false)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference='SilentlyContinue'; " + script));

        using var cmd = client.CreateCommand($"powershell -NoProfile -NonInteractive -EncodedCommand {encoded}");
        cmd.CommandTimeout = CommandTimeout;
        var output = cmd.Execute();

        result.AddLog($"PS> {script}");
        if (!string.IsNullOrWhiteSpace(output))
            result.AddLog(output.TrimEnd());
        if (!string.IsNullOrWhiteSpace(cmd.Error) && !cmd.Error.Contains("#< CLIXML"))
            result.AddLog($"STDERR: {cmd.Error.TrimEnd()}");

        if (throwOnError && cmd.ExitStatus != 0)
            throw new InvalidOperationException($"PowerShell failed (exit {cmd.ExitStatus})");

        return output;
    }
}
