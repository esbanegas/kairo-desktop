/**
 * KairoUpdater — External update process for Kairo POS
 * 
 * This process is launched by Electron BEFORE it quits.
 * It waits for the Electron PID to die, then replaces files,
 * updates version.json, and relaunches KAIRO POs.exe.
 * 
 * Usage:
 *   kairo-updater.exe --script <path> --pid <electronPid> [--restart]
 */

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Serialization;

// kairo-updater.exe solo existe para Windows (win-x64); lo usan ServiceController y Process.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

// ── Parse arguments ───────────────────────────────────────────────────────────
string? scriptPath = null;
int     targetPid  = 0;
bool    doRestart  = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i].ToLower())
    {
        case "--script":  scriptPath = args[++i]; break;
        case "--pid":     int.TryParse(args[++i], out targetPid); break;
        case "--restart": doRestart = true; break;
    }
}

// ── Setup logging ─────────────────────────────────────────────────────────────
var logDir  = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KairoPOS", "logs");
Directory.CreateDirectory(logDir);
var logPath = Path.Combine(logDir, "updater.log");

void Log(string msg)
{
    var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}";
    Console.WriteLine(line);
    File.AppendAllText(logPath, line + Environment.NewLine);
}

Log("=== Kairo Updater started ===");
Log($"Script: {scriptPath}");
Log($"Target PID: {targetPid}");

// ── Limpiar restos de un self-update anterior ─────────────────────────────────
// Ver SelfUpdate() más abajo: al reemplazarse a sí mismo, este proceso renombra
// su propio .exe en ejecución a "*.exe.old" en vez de borrarlo (Windows no deja
// borrar un binario mientras corre, pero sí renombrarlo). Para cuando esta
// corrida arranca, el proceso que dejó ese .old ya terminó hace rato y el
// archivo esta libre.
try
{
    var selfDir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
    if (!string.IsNullOrEmpty(selfDir))
    {
        foreach (var leftover in Directory.GetFiles(selfDir, "*.exe.old"))
        {
            try { File.Delete(leftover); Log($"Limpieza: eliminado {leftover}"); }
            catch (Exception ex) { Log($"WARNING: no se pudo limpiar {leftover}: {ex.Message}"); }
        }
    }
}
catch (Exception ex) { Log($"WARNING: limpieza de restos de self-update fallo: {ex.Message}"); }

// ── Validate input ────────────────────────────────────────────────────────────
if (string.IsNullOrEmpty(scriptPath) || !File.Exists(scriptPath))
{
    Log("ERROR: update-script.json not found or not specified.");
    Environment.Exit(1);
}

// ── Parse update script ───────────────────────────────────────────────────────
UpdateScript script;
try
{
    var json = File.ReadAllText(scriptPath);
    script = JsonSerializer.Deserialize<UpdateScript>(json, new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true
    }) ?? throw new Exception("Script deserialization returned null");
}
catch (Exception ex)
{
    Log($"ERROR: Failed to parse update script: {ex.Message}");
    Environment.Exit(1);
    return;
}

Log($"Updating to version: {script.Version}");

// ── Self-update: reemplazar este mismo kairo-updater.exe ─────────────────────
// Se hace de PRIMERO, antes de tocar Electron o el backend, y nunca bloquea el
// resto del proceso (falla en silencio si algo sale mal: la actualizacion de
// la app sigue con el binario actual). El binario que queda en disco lo
// recoge el PROXIMO intento de actualizacion — incluido un reintento manual
// tras un fallo — sin que el cliente tenga que reinstalar a mano. Ver
// SelfUpdate() para el detalle de por que renombrar (no borrar) funciona con
// un .exe en ejecucion.
var updaterPkg = script.Packages.FirstOrDefault(p => p.Name == "updater");
if (updaterPkg != null)
{
    try { SelfUpdate(updaterPkg, Log); }
    catch (Exception ex) { Log($"WARNING: self-update de kairo-updater.exe fallo: {ex.Message}"); }
}

// ── Wait for Electron to exit ─────────────────────────────────────────────────
if (targetPid > 0)
{
    Log($"Waiting for PID {targetPid} to exit...");
    try
    {
        using var proc = Process.GetProcessById(targetPid);
        bool exited = proc.WaitForExit(15_000); // max 15s
        if (!exited)
        {
            Log("WARNING: Process did not exit in 15s. Forcing kill...");
            proc.Kill(true);
            await Task.Delay(2000);
        }
    }
    catch (ArgumentException)
    {
        Log("Process already exited.");
    }
}

// ── Servidor con el backend como servicio de Windows (F4R, paso 2) ─────────
// docs/acceso-web-y-servicio/fases/F4R-servidor-siempre-arriba.md.
// En un Servidor con servicio, ENLIPWebApi.exe corre con la cuenta virtual
// NT SERVICE\KairoPOSApi: este proceso (usuario sin elevar) NO puede matarlo,
// pero el instalador da a ese usuario permiso para detener e iniciar el
// servicio. Sin servicio (Standalone, Cliente, Servidor antiguo) todo sigue
// exactamente como antes.
const string BackendServiceName = "KairoPOSApi";
using var backendService = OpenBackendService(BackendServiceName);
var updatesBackend = script.Packages.Any(p => p.Name == "backend");
string? backendServiceError = null;
if (backendService != null)
{
    Log($"Servicio {BackendServiceName} detectado (estado: {StatusOf(backendService)}).");
    if (updatesBackend)
    {
        var stopError = StopBackendService(backendService, Log);
        if (stopError != null)
        {
            Log($"ERROR: no se pudo detener el servicio: {stopError}");
            backendServiceError = $"No se pudo detener el servidor de Kairo para actualizarlo: {stopError}. No se cambio nada.";
        }
    }
    else
    {
        Log("La actualizacion no trae backend: el servicio no se toca.");
    }
}

// Sin servicio, se espera (y si hace falta se mata) el backend que lanzo
// Electron. Con servicio, solo si se detuvo para reemplazar el backend: asi
// se espera a que el proceso suelte los archivos.
if (backendService == null || (updatesBackend && backendServiceError == null))
{
    // ── Wait for the backend to actually die ─────────────────────────────────────
    // Electron llama a stopBackend() (taskkill /IM ENLIPWebApi.exe /F) antes de
    // lanzar este updater, pero taskkill retorna cuando SOLICITA la terminacion, no
    // cuando Windows ya libero los handles. ENLIPWebApi.exe pesa ~148 MB: si todavia
    // esta abierto cuando extraemos backend.zip encima, ExtractToFile lanza
    // excepcion, se hace rollback y la actualizacion no se aplica.
    // Se espera al nombre del proceso (no a un PID) a proposito: el backend se lanza
    // detached y puede haber sobrevivido a una sesion anterior de Electron, asi que
    // este updater no conoce su PID.
    const string BackendProcessName = "ENLIPWebApi";
    var backendWait = Stopwatch.StartNew();
    while (backendWait.ElapsedMilliseconds < 20_000)
    {
        var running = Process.GetProcessesByName(BackendProcessName);
        if (running.Length == 0) break;
        foreach (var p in running) p.Dispose();
        Log($"Waiting for {BackendProcessName}.exe to exit...");
        await Task.Delay(1000);
    }
    foreach (var stubborn in Process.GetProcessesByName(BackendProcessName))
    {
        try
        {
            Log($"WARNING: {BackendProcessName}.exe still running after 20s. Forcing kill...");
            stubborn.Kill(true);
            stubborn.WaitForExit(5000);
        }
        catch (Exception ex) { Log($"WARNING: could not kill {BackendProcessName}.exe: {ex.Message}"); }
        finally { stubborn.Dispose(); }
    }

    await Task.Delay(1000); // extra buffer for file handles to release
}

// Con servicio: aunque ya este detenido, Windows (o el antivirus revisando el
// .exe) puede tener ENLIPWebApi.exe abierto un momento mas. Se espera a poder
// abrirlo en exclusiva para no fallar la extraccion por un bloqueo pasajero.
if (backendService != null && updatesBackend && backendServiceError == null)
{
    var backendDest = script.Packages.First(p => p.Name == "backend").Dest;
    await WaitForFileUnlocked(Path.Combine(backendDest, "ENLIPWebApi.exe"), TimeSpan.FromSeconds(30), Log);
}

// ── Create backup of current binaries ────────────────────────────────────────
var backupDir = Path.Combine(script.AppRoot, "updater", "backup");
Directory.CreateDirectory(backupDir);

foreach (var pkg in script.Packages)
{
    try
    {
        if (pkg.Name == "frontend")
        {
            var asarPath = Path.Combine(pkg.Dest, "app.asar");
            if (File.Exists(asarPath))
            {
                File.Copy(asarPath, Path.Combine(backupDir, "app.asar.bak"), overwrite: true);
                Log($"Backed up: app.asar");
            }
        }
        else if (pkg.Name == "backend")
        {
            var backendBak = Path.Combine(backupDir, "api_bak");
            if (Directory.Exists(backendBak)) Directory.Delete(backendBak, recursive: true);
            if (Directory.Exists(pkg.Dest))
            {
                CopyDirectory(pkg.Dest, backendBak);
                Log($"Backed up: api/ → api_bak/");
            }
        }
    }
    catch (Exception ex)
    {
        Log($"WARNING: Could not backup {pkg.Name}: {ex.Message}");
    }
}

// ── Apply packages ────────────────────────────────────────────────────────────
bool success = backendServiceError == null;
string? failureReason = backendServiceError;
var anyPackageApplied = false;

foreach (var pkg in script.Packages)
{
    if (!success) break; // no se pudo detener el servicio: no se toca nada
    if (pkg.Name == "updater") continue; // ya se manejo arriba, en SelfUpdate()

    Log($"Applying {pkg.Name} from {pkg.Source}...");
    try
    {
        if (!File.Exists(pkg.Source))
        {
            Log($"  SKIP: {pkg.Source} not found");
            continue;
        }

        Directory.CreateDirectory(pkg.Dest);
        anyPackageApplied = true;

        // Extract zip, skipping protected files
        using var zip = ZipFile.OpenRead(pkg.Source);
        foreach (var entry in zip.Entries)
        {
            // Skip directories
            if (string.IsNullOrEmpty(entry.Name)) continue;

            // Check if this file is protected
            bool isProtected = pkg.Protected?.Any(p =>
                entry.FullName.EndsWith(p, StringComparison.OrdinalIgnoreCase)) ?? false;

            if (isProtected)
            {
                Log($"  PROTECTED (skip): {entry.FullName}");
                continue;
            }

            var destPath = Path.Combine(pkg.Dest, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            entry.ExtractToFile(destPath, overwrite: true);
        }

        Log($"  OK: {pkg.Name} applied.");
    }
    catch (Exception ex)
    {
        Log($"  ERROR applying {pkg.Name}: {ex.Message}");
        success = false;
        failureReason = $"No se pudo aplicar el paquete '{pkg.Name}': {ex.Message}";
        break;
    }
}

// ── F4R: arrancar el servicio con el backend nuevo ──────────────────────────
// Si no arranca, se trata como actualizacion fallida: se restaura la version
// anterior (abajo) y se vuelve a iniciar el servicio con ella.
if (success && backendService != null && updatesBackend)
{
    var startError = StartBackendService(backendService, Log);
    if (startError != null)
    {
        Log($"ERROR: el servicio no arranco con el backend nuevo: {startError}");
        success = false;
        failureReason = $"El servidor de Kairo no arranco con la version nueva ({startError}). Se restauro la version anterior.";
        StopBackendService(backendService, Log); // soltar los archivos antes de restaurar
    }
}

// ── Update version.json ───────────────────────────────────────────────────────
if (success && !string.IsNullOrEmpty(script.VersionJsonPath) && File.Exists(script.VersionJsonPath))
{
    try
    {
        var versionJson = File.ReadAllText(script.VersionJsonPath);
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(versionJson) ?? new();
        // Conservar el JsonElement original en cada campo que no tocamos: con
        // GetRawText().Trim('"') todo se reescribia como string y db_schema
        // pasaba de 284 a "284" en cada actualizacion, corrompiendo el tipo
        // para quien lea version.json despues.
        var mutable = dict.ToDictionary(k => k.Key, v => (object)v.Value);

        mutable["version"]    = script.Version;
        mutable["channel"]    = script.Channel ?? "production";

        File.WriteAllText(script.VersionJsonPath,
            JsonSerializer.Serialize(mutable, new JsonSerializerOptions { WriteIndented = true }));

        Log($"version.json updated to {script.Version} (channel: {mutable["channel"]})");
    }
    catch (Exception ex)
    {
        Log($"WARNING: Could not update version.json: {ex.Message}");
    }
}

// ── Rollback on failure ───────────────────────────────────────────────────────
if (!success && anyPackageApplied)
{
    Log("ROLLING BACK...");
    try
    {
        // Restore app.asar
        var asarBak = Path.Combine(backupDir, "app.asar.bak");
        var asarDest = script.Packages.FirstOrDefault(p => p.Name == "frontend")?.Dest;
        if (File.Exists(asarBak) && asarDest != null)
        {
            File.Copy(asarBak, Path.Combine(asarDest, "app.asar"), overwrite: true);
            Log("Restored app.asar from backup.");
        }

        // Restore backend
        var backendBak = Path.Combine(backupDir, "api_bak");
        var backendDest = script.Packages.FirstOrDefault(p => p.Name == "backend")?.Dest;
        if (Directory.Exists(backendBak) && backendDest != null)
        {
            if (Directory.Exists(backendDest)) Directory.Delete(backendDest, recursive: true);
            CopyDirectory(backendBak, backendDest);
            Log("Restored api/ from backup.");
        }
    }
    catch (Exception ex)
    {
        Log($"CRITICAL: Rollback failed: {ex.Message}");
    }
}

// ── F4R: el Servidor nunca queda sin backend ────────────────────────────────
// Con o sin exito, y aunque Electron lo haya detenido antes de lanzar este
// updater, el servicio queda corriendo (con la version nueva o la anterior).
if (backendService != null)
{
    var runError = StartBackendService(backendService, Log);
    if (runError != null) Log($"ERROR: el servicio {BackendServiceName} no quedo corriendo: {runError}");
}

// ── Report the outcome back to the app ────────────────────────────────────────
// La app se relanza SIEMPRE, con o sin exito: dejar al usuario sin Kairo seria
// peor que dejarlo con la version anterior. Pero relanzar en silencio hace que
// una actualizacion fallida se vea EXACTAMENTE igual que una exitosa — el
// usuario cree que actualizo y solo el log dice lo contrario. Este archivo es
// el canal para que Electron lo detecte al arrancar y lo muestre.
try
{
    var resultPath = Path.Combine(Path.GetDirectoryName(scriptPath)!, "update-result.json");
    var payload = new Dictionary<string, object?>
    {
        ["success"] = success,
        ["version"] = script.Version,
        ["timestamp"] = DateTime.UtcNow.ToString("o"),
        ["error"] = failureReason,
        ["logPath"] = logPath,
    };
    File.WriteAllText(resultPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    Log($"Resultado escrito en: {resultPath}");
}
catch (Exception ex)
{
    Log($"WARNING: no se pudo escribir update-result.json: {ex.Message}");
}

// ── Clean up download temp files ──────────────────────────────────────────────
// No se borra update-result.json: lo consume Electron en el proximo arranque.
try
{
    if (File.Exists(scriptPath)) File.Delete(scriptPath);
    foreach (var pkg in script.Packages)
        if (File.Exists(pkg.Source)) File.Delete(pkg.Source);
}
catch { /* silent */ }

// ── Relaunch app ──────────────────────────────────────────────────────────────
if (doRestart && !string.IsNullOrEmpty(script.AppExe) && File.Exists(script.AppExe))
{
    Log($"Relaunching: {script.AppExe}");
    Process.Start(new ProcessStartInfo
    {
        FileName        = script.AppExe,
        UseShellExecute = true,
    });
}

Log(success ? "=== Update completed successfully ===" : "=== Update failed (rolled back) ===");

// ─── Helpers ──────────────────────────────────────────────────────────────────

// Reemplaza el kairo-updater.exe EN EJECUCION por el que se acaba de
// descargar. Funciona porque Windows permite renombrar (no borrar) el
// archivo de un proceso en ejecucion: el proceso actual sigue corriendo
// desde el archivo renombrado hasta que termina, y el nombre original queda
// libre de inmediato para el binario nuevo. El ".old" resultante lo limpia
// la PROXIMA corrida (ver el bloque de limpieza al inicio de este archivo),
// para entonces ya nadie lo tiene abierto.
static void SelfUpdate(UpdatePackage pkg, Action<string> log)
{
    if (!File.Exists(pkg.Source))
    {
        log($"  SKIP self-update: {pkg.Source} no encontrado.");
        return;
    }

    var currentExePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
    if (string.IsNullOrEmpty(currentExePath))
    {
        log("  SKIP self-update: no se pudo determinar la ruta del ejecutable actual.");
        return;
    }

    var oldPath = currentExePath + ".old";
    try { if (File.Exists(oldPath)) File.Delete(oldPath); } catch { /* se reintenta en la proxima corrida */ }

    File.Move(currentExePath, oldPath);
    File.Copy(pkg.Source, currentExePath, overwrite: true);
    log($"  OK: kairo-updater.exe reemplazado ({Path.GetFileName(oldPath)} pendiente de limpieza).");
}

// ── Servicio del backend (F4R) ───────────────────────────────────────────────
// null si el servicio no existe (Standalone, Cliente, Servidor antiguo).
static ServiceController? OpenBackendService(string name)
{
    if (!OperatingSystem.IsWindows()) return null;
    var service = new ServiceController(name);
    try
    {
        _ = service.Status;
        return service;
    }
    catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1060 })
    {
        service.Dispose(); // ERROR_SERVICE_DOES_NOT_EXIST
        return null;
    }
    catch (InvalidOperationException)
    {
        return service; // existe, pero este usuario no puede ni consultarlo: lo dira Stop/Start
    }
}

static string StatusOf(ServiceController service)
{
    try { service.Refresh(); return service.Status.ToString(); }
    catch (InvalidOperationException) { return "desconocido"; }
}

static string? StopBackendService(ServiceController service, Action<string> log)
{
    try
    {
        service.Refresh();
        if (service.Status == ServiceControllerStatus.Stopped) { log("Servicio ya detenido."); return null; }
        if (service.Status != ServiceControllerStatus.StopPending) { log("Deteniendo servicio..."); service.Stop(); }
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
        log("Servicio detenido.");
        return null;
    }
    catch (System.ServiceProcess.TimeoutException) { return "el servicio no se detuvo en 60 s"; }
    catch (InvalidOperationException ex) { return DescribeServiceError(ex); }
}

static string? StartBackendService(ServiceController service, Action<string> log)
{
    try
    {
        service.Refresh();
        if (service.Status == ServiceControllerStatus.Running) { log("Servicio en ejecucion."); return null; }
        if (service.Status == ServiceControllerStatus.StopPending)
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
        if (service.Status != ServiceControllerStatus.StartPending) { log("Iniciando servicio..."); service.Start(); }
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(90));
        log("Servicio en ejecucion.");
        return null;
    }
    catch (System.ServiceProcess.TimeoutException) { return "el servicio no arranco en 90 s"; }
    catch (InvalidOperationException ex) { return DescribeServiceError(ex); }
}

static async Task WaitForFileUnlocked(string path, TimeSpan timeout, Action<string> log)
{
    if (!File.Exists(path)) return;
    var sw = Stopwatch.StartNew();
    while (true)
    {
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            if (sw.Elapsed.TotalSeconds >= 1)
                log($"{Path.GetFileName(path)} liberado tras {sw.Elapsed.TotalSeconds:0.0} s.");
            return;
        }
        catch (IOException) when (sw.Elapsed < timeout)
        {
            await Task.Delay(500);
        }
        catch (Exception ex)
        {
            log($"WARNING: {Path.GetFileName(path)} sigue bloqueado: {ex.Message}");
            return; // la extraccion fallara y se hara la vuelta atras, como antes
        }
    }
}

// Acceso denegado = otro usuario de Windows abrio Kairo en el Servidor (R-3):
// solo el que lo instalo puede detener e iniciar el servicio.
static string DescribeServiceError(InvalidOperationException ex) =>
    ex.InnerException is Win32Exception { NativeErrorCode: 5 }
        ? "este usuario de Windows no tiene permiso sobre el servidor de Kairo; actualice desde el usuario que instalo Kairo en esta PC"
        : ex.InnerException?.Message ?? ex.Message;

static void CopyDirectory(string source, string dest)
{
    Directory.CreateDirectory(dest);
    foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
    {
        var relative = Path.GetRelativePath(source, file);
        var destFile = Path.Combine(dest, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
        File.Copy(file, destFile, overwrite: true);
    }
}

// ─── Models ───────────────────────────────────────────────────────────────────
record UpdateScript(
    [property: JsonPropertyName("version")]        string Version,
    [property: JsonPropertyName("channel")]        string? Channel,
    [property: JsonPropertyName("timestamp")]      string Timestamp,
    [property: JsonPropertyName("appRoot")]        string AppRoot,
    [property: JsonPropertyName("appExe")]         string AppExe,
    [property: JsonPropertyName("versionJsonPath")]string VersionJsonPath,
    [property: JsonPropertyName("packages")]       List<UpdatePackage> Packages
);

record UpdatePackage(
    [property: JsonPropertyName("name")]      string Name,
    [property: JsonPropertyName("source")]    string Source,
    [property: JsonPropertyName("dest")]      string Dest,
    [property: JsonPropertyName("protected")] List<string>? Protected
);
