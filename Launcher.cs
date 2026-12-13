// project: TheVild
global using System.IO;

// ==================== Services: settings, launching, network ====================
namespace LeoniX.Services
{
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Windows.Media.Imaging;
using System.Security.Cryptography;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Runtime.InteropServices;
using System.Buffers.Binary;

// ----- AdminControl -----
public sealed record AdminModule(int Slot, string File, string Role)
{
    public override string ToString() => $"{Slot} · {Path.GetFileName(File)}";
}
public sealed record AdminState(int Pid, long Updated, bool Busy, IReadOnlyList<AdminModule> Modules);

public sealed class AdminControl(string dataFolder)
{
    static readonly JsonSerializerOptions Json = new() {PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase};
    readonly SemaphoreSlim gate = new(1, 1);
    string ActiveFile => Path.Combine(dataFolder, "admin", "active.txt");
    public string DirectoryPath => File.Exists(ActiveFile) ? File.ReadAllText(ActiveFile).Trim() : "";

    // Каждый запуск игры оставляет копии DLL (около 10 МБ) и список модов. Прошлые удаляются, пока игра закрыта;
    // свежие не трогаем: игра могла ещё не успеть их прочитать.
    public static void RemoveOldSessions(string dataFolder)
    {
        try {
            if (Process.GetProcessesByName("larp").Length > 0) return;
            var old = DateTime.UtcNow.AddMinutes(-10);
            var admin = Path.Combine(dataFolder, "admin");
            if (Directory.Exists(admin))
                foreach (var folder in Directory.GetDirectories(admin))
                    if (Guid.TryParseExact(Path.GetFileName(folder), "N", out _) && Directory.GetCreationTimeUtc(folder) < old) Directory.Delete(folder, true);
            if (Directory.Exists(dataFolder))
                foreach (var file in Directory.GetFiles(dataFolder, "session-*.json"))
                    if (File.GetLastWriteTimeUtc(file) < old) File.Delete(file);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static string CreateSession(string dataFolder)
    {
        var root = Path.Combine(Path.GetFullPath(dataFolder), "admin");
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(root, "active.tmp");
        File.WriteAllText(temporary, folder);
        File.Move(temporary, Path.Combine(root, "active.txt"), true);
        return folder;
    }

    public AdminState? ReadState()
    {
        var folder = DirectoryPath;
        if (folder == "") return null;
        try {
            var state = JsonSerializer.Deserialize<AdminState>(File.ReadAllText(Path.Combine(folder, "state.json")), Json);
            if (state == null || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - state.Updated > 5000) return null;
            using var process = Process.GetProcessById(state.Pid);
            return process.HasExited ? null : state;
        } catch (Exception error) when (error is IOException or JsonException or ArgumentException or InvalidOperationException) {return null;}
    }

    public async Task<string> Execute(string op, AdminModule? module = null, string? file = null)
    {
        await gate.WaitAsync();
        try {
            var state = ReadState() ?? throw new InvalidOperationException("Wait for the game started by this LeoniX to load.");
            if (state.Busy) throw new InvalidOperationException("The previous DLL swap is still running.");
            var folder = DirectoryPath;
            var id = Guid.NewGuid().ToString("N");
            var command = new Dictionary<string, object> {{"id", id}, {"op", op}};
            if (op is "replace" or "unload") command["slot"] = module?.Slot ?? throw new InvalidOperationException("Select a loaded DLL.");
            if (op is "load" or "replace") {
                var path = Path.GetFullPath(file ?? throw new InvalidOperationException("Select a DLL."));
                var check = Validation.Mod(path);
                if (check.Api == "unknown") throw new InvalidDataException("A DLL with the LeoniX Hot v1 or TheVild v1 API is required.");
                if (op == "replace" && (module!.Role == "extension") != (check.Api == "thevild-v1"))
                    throw new InvalidDataException("Choose a DLL with the same API as the replacement.");
                command["file"] = path;
                command["sha256"] = check.Sha256;
                command["role"] = check.Api == "thevild-v1" ? "extension" : "mod";
            }
            var request = Path.Combine(folder, "request-" + id + ".json");
            var response = Path.Combine(folder, "response-" + id + ".json");
            var temporary = request + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(command, Json));
            File.Move(temporary, request);
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(22)) {
                if (File.Exists(response)) {
                    using var result = JsonDocument.Parse(await File.ReadAllTextAsync(response));
                    File.Delete(response);
                    if (result.RootElement.GetProperty("id").GetString() != id) throw new InvalidDataException("The reply belongs to another command.");
                    var message = result.RootElement.GetProperty("message").GetString() ?? "";
                    if (!result.RootElement.GetProperty("ok").GetBoolean()) throw new InvalidOperationException(message);
                    return op switch {"load" => "DLL loaded.", "replace" => "DLL replaced without restarting the game.", "unload" => "DLL unloaded.", _ => message};
                }
                await Task.Delay(100);
            }
            if (File.Exists(request)) File.Delete(request);
            throw new TimeoutException("The game did not answer. Refresh the module list to check the result.");
        } finally {gate.Release();}
    }
}

// ----- Languages -----
// Interface translations from languages.txt: one language per line,
// "code|own name|text|text|…" in the same order as the English line.
public static class Languages
{
    public static IReadOnlyList<(string Code, string Name)> All => data.Value.List;
    static readonly Lazy<(List<(string Code, string Name)> List, Dictionary<string, Dictionary<string, string>> Texts)> data = new(Load);

    static (List<(string, string)>, Dictionary<string, Dictionary<string, string>>) Load()
    {
        using var stream = typeof(Languages).Assembly.GetManifestResourceStream("languages.txt")!;
        using var reader = new StreamReader(stream);
        var rows = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.Split('|')).ToList();
        var english = rows.Single(x => x[0] == "en");
        var texts = new Dictionary<string, Dictionary<string, string>>();
        foreach (var row in rows) {
            if (row.Length != english.Length) throw new InvalidDataException("languages.txt: " + row[0]);
            var map = new Dictionary<string, string>();
            for (var i = 2; i < row.Length; i++) map[english[i]] = row[i];
            texts[row[0]] = map;
        }
        return (rows.Select(x => (x[0], x[1])).ToList(), texts);
    }

    // English is written in the code; other languages are looked up by the English text.
    // What has no translation yet is shown in English.
    public static string Text(string code, string english)
    {
        if (code != "en" && data.Value.Texts.TryGetValue(code, out var map) && map.TryGetValue(english, out var translated)) return translated;
        return english;
    }
}

// ----- MapService -----
// Карты .lxmap. Работают на larp.exe игрока: его файлы и скрипт запуска не меняются. Рядом с ним кладётся
// маленький hid.dll (maps-hook), который при заданном LEONIX_MAP отдаёт ранний вызов игры моду карты.
public class MapPack
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public bool Enabled { get; set; }
    public string ModSha256 { get; set; } = "";
    public string Source { get; set; } = "";
    public DateTime? InjectedAt { get; set; }
}

public class MapService(Store store)
{
    const long FileLimit = 256L * 1024 * 1024;
    public static bool ValidId(string id) => Regex.IsMatch(id ?? "", @"\A[a-z0-9][a-z0-9-]{0,31}\z");
    public string Folder(MapPack map)
    {
        if (!ValidId(map.Id)) throw new InvalidDataException("Invalid map ID.");
        return System.IO.Path.Combine(store.Folder, "maps", map.Id);
    }

    static readonly int[] Parts = [101, 102, 103, 104];
    const string EngineVersion = "1.3.3";
    // larp.exe и программа карты поставляются вместе с лаунчером: игроку нужен только файл .lxmap.
    public Func<string> Engine { get; set; } = () => System.IO.Path.Combine(AppContext.BaseDirectory, "maps-engine");

    // Один файл карты (архив из частей) или любая из частей 101–104.lxmap, если остальные лежат рядом.
    static Dictionary<int, byte[]> ReadParts(string file)
    {
        var parts = new Dictionary<int, byte[]>();
        using var stream = File.OpenRead(file);
        var packed = stream.ReadByte() == 'P' && stream.ReadByte() == 'K';
        stream.Position = 0;
        if (packed) {
            using var zip = new System.IO.Compression.ZipArchive(stream);
            foreach (var id in Parts) {
                var entry = zip.GetEntry(id + ".lxmap") ?? throw new InvalidDataException("The map file has no part " + id + ".");
                if (entry.Length > FileLimit) throw new InvalidDataException("The map file is too large.");
                var bytes = new byte[entry.Length];
                using var input = entry.Open(); input.ReadExactly(bytes);
                parts[id] = bytes;
            }
        } else {
            if (!Regex.IsMatch(System.IO.Path.GetFileName(file), @"(?i)\A10[1-4]\.lxmap\z")) throw new InvalidDataException("This is not a .lxmap map file.");
            foreach (var id in Parts) {
                var path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file))!, id + ".lxmap");
                if (!File.Exists(path)) throw new InvalidDataException("Missing next to the chosen file: " + id + ".lxmap.");
                if (new FileInfo(path).Length > FileLimit) throw new InvalidDataException("The map file is too large.");
                parts[id] = File.ReadAllBytes(path);
            }
        }
        if (parts.Values.Any(x => x.Length < 12 || !(x.AsSpan(0, 8).SequenceEqual("LXMAP01\0"u8) || x.AsSpan(0, 8).SequenceEqual("LXMAP02\0"u8))))
            throw new InvalidDataException("The map file is damaged or is not a .lxmap.");
        if (parts.Values.Sum(x => (long)x.Length) >= FileLimit - 4 * 1024 * 1024) throw new InvalidDataException("The map is larger than the game can load (256 MB).");
        return parts;
    }

    // В папке карты лежат части 101–104.lxmap или один файл .lxmap.
    static string Entry(string path)
    {
        if (!Directory.Exists(path)) return path;
        var first = System.IO.Path.Combine(path, "101.lxmap");
        if (File.Exists(first)) return first;
        var files = Directory.GetFiles(path, "*.lxmap");
        return files.Length == 1 ? files[0] : throw new InvalidDataException("No map in the folder: files 101–104.lxmap or one .lxmap file are needed.");
    }

    // Папка карты; у карт, добавленных раньше, сохранён путь к файлу.
    public static string SourceFolder(MapPack map) => map.Source == "" || Directory.Exists(map.Source) ? map.Source : System.IO.Path.GetDirectoryName(map.Source) ?? "";

    public static DateTime SourceTime(string path) => Directory.Exists(path)
        ? Directory.GetFiles(path, "*.lxmap").Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max()
        : File.GetLastWriteTimeUtc(path);

    public MapPack Import(string path, MapPack? existing = null, string? name = null)
    {
        var file = Entry(path);
        var parts = ReadParts(file);
        var engine = Engine();
        var code = System.IO.Path.Combine(engine, "mapmod.dll");
        if (!File.Exists(code)) throw new FileNotFoundException("The launcher has no map module (maps-engine folder). Reinstall the launcher.");
        var title = System.IO.Path.GetFileNameWithoutExtension(file);
        if (Regex.IsMatch(title, @"\A10[1-4]\z")) title = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Directory.Exists(path) ? System.IO.Path.GetFullPath(path) : "TestGround"));
        var id = Regex.Replace(title.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        id = id == "" ? "map" : id[..Math.Min(id.Length, 32)].TrimEnd('-');
        var map = new MapPack {Id = existing?.Id ?? id, Name = Validation.Name(name ?? title), Version = EngineVersion, Enabled = existing?.Enabled ?? true, Source = System.IO.Path.GetFullPath(path)};
        var folder = Folder(map);
        var staging = folder + ".new-" + Guid.NewGuid().ToString("N");
        try {
            Directory.CreateDirectory(staging);
            var mod = System.IO.Path.Combine(staging, "lxmap.dll");
            File.Copy(code, mod);
            // Город не стирается: вместо частей 101 и 102 кладётся по одной записи, не совпадающей ни с чем.
            parts[101] = Idle(parts[101], 0);
            parts[102] = Idle(parts[102], 1);
            Embed(mod, parts);
            map.ModSha256 = Validation.Hash(mod);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.Move(staging, folder);
        } finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
        var place = store.Data.Maps.FindIndex(x => x.Id == map.Id);
        store.Data.Maps.RemoveAll(x => x.Id == map.Id);
        if (map.Enabled) foreach (var other in store.Data.Maps) other.Enabled = false;
        store.Data.Maps.Insert(place < 0 ? store.Data.Maps.Count : place, map); store.Save();
        return map;
    }

    static byte[] Idle(byte[] part, int number)
    {
        var length = (int)(BinaryPrimitives.ReadUInt32LittleEndian(part.AsSpan(24)) & 0x7FFFFFFF);
        var one = part.AsSpan(0, 28 + length).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(one.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(one.AsSpan(12), 0x7FFFFFFF00000000 + ((ulong)number << 28)); // вне любого архива; записи не должны пересекаться
        return one;
    }

    [DllImport("kernel32.dll", EntryPoint = "BeginUpdateResourceW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr BeginUpdateResource(string file, bool deleteExisting);
    [DllImport("kernel32.dll", EntryPoint = "UpdateResourceW", SetLastError = true)]
    static extern bool UpdateResource(IntPtr update, IntPtr type, IntPtr name, ushort language, byte[] data, int size);
    [DllImport("kernel32.dll", EntryPoint = "EndUpdateResourceW", SetLastError = true)]
    static extern bool EndUpdateResource(IntPtr update, bool discard);

    // Части карты кладутся в ресурсы DLL, откуда её код их и читает.
    static void Embed(string dll, Dictionary<int, byte[]> parts)
    {
        var update = BeginUpdateResource(dll, false);
        if (update == IntPtr.Zero) throw new IOException("Could not prepare the map.");
        var done = parts.All(x => UpdateResource(update, 10, x.Key, 1033, x.Value, x.Value.Length));
        if (!EndUpdateResource(update, !done) || !done) throw new IOException("Could not write the map.");
    }

    public void Toggle(MapPack map, bool enabled)
    {
        foreach (var other in store.Data.Maps) other.Enabled = false;
        map.Enabled = enabled; store.Save();
    }

    public void Remove(MapPack map)
    {
        var folder = Folder(map);
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        store.Data.Maps.Remove(map); store.Save();
    }

    // Готовит запуск карты на larp.exe игрока и возвращает путь к lxmap.dll.
    public string Prepare(MapPack map, string launcher, string game)
    {
        var mod = System.IO.Path.Combine(Folder(map), "lxmap.dll");
        // Лаунчер с обновлённым модулем карт пересобирает карту из её файла сам.
        var code = System.IO.Path.Combine(Engine(), "mapmod.dll");
        if (File.Exists(code) && (File.Exists(map.Source) || Directory.Exists(map.Source)) && File.Exists(mod) && File.GetLastWriteTimeUtc(code) > File.GetLastWriteTimeUtc(mod)) map = Import(map.Source, map, map.Name);
        if (!File.Exists(mod) || Validation.Hash(mod) != map.ModSha256) throw new InvalidDataException("The map files changed. Add the map again.");
        var hook = System.IO.Path.Combine(Engine(), "hid.dll");
        if (!File.Exists(hook)) throw new FileNotFoundException("The launcher has no map module (maps-engine folder). Reinstall the launcher.");
        var target = System.IO.Path.Combine(game, "hid.dll");
        if (File.Exists(target) && Validation.Hash(target) != Validation.Hash(hook)) {
            // Свою прежнюю версию обновляем, чужой файл не трогаем.
            var ours = new FileInfo(target).Length < 4 * 1024 * 1024 && File.ReadAllBytes(target).AsSpan().IndexOf(Encoding.Unicode.GetBytes("LEONIX_MAP")) >= 0;
            if (!ours) throw new InvalidDataException("The game folder already has another hid.dll, the map cannot be connected: " + target);
            File.Copy(hook, target, true);
        }
        else if (!File.Exists(target)) File.Copy(hook, target);
        return mod;
    }

    // Карта идёт с обычными сохранениями игры, поэтому перед запуском делается их копия (храним 5 последних).
    public string? BackupSaves(string launcher)
    {
        var data = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(launcher))!, "data");
        if (!Directory.Exists(data)) return null;
        var backups = System.IO.Path.Combine(store.Folder, "maps", "save-backups");
        var destination = System.IO.Path.Combine(backups, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        long copied = 0;
        foreach (var title in Directory.EnumerateDirectories(data))
            foreach (var kind in new[] {"saves", "storage"}) {
                var folder = System.IO.Path.Combine(title, kind);
                if (!Directory.Exists(folder)) continue;
                var target = System.IO.Path.Combine(destination, System.IO.Path.GetFileName(title));
                Directory.CreateDirectory(target);
                OnlineLaunch.CopyTree(folder, System.IO.Path.Combine(target, kind), ref copied);
            }
        if (!Directory.Exists(destination)) return null;
        foreach (var old in Directory.GetDirectories(backups).OrderDescending().Skip(5)) Directory.Delete(old, true);
        return destination;
    }
}

// ----- LaunchService -----
public class LaunchService(Store store)
{
    public Action<string>? Log { get; set; }
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => false;
    public Func<string>? ComponentDirectory { get; set; }
    public static bool IsMultiplayer(ModEntry mod) => mod.Name == "LeoniX Multiplayer"
        || mod.Sources.Any(x => Path.GetFileName(x).Equals("LeoniX Multiplayer.dll", StringComparison.OrdinalIgnoreCase));
    public string Components => ComponentDirectory?.Invoke() ?? Path.Combine(AppContext.BaseDirectory, "multiplayer");
    public LauncherEntry Selected => store.Data.Launchers.FirstOrDefault(x => x.Id == store.Data.Selected) ?? throw new InvalidOperationException("Add and select a launcher.");
    public string CopyLogo(string? file)
    {
        if (string.IsNullOrEmpty(file)) return "";
        if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException("Logo: 4 MB at most.");
        var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.DecodePixelWidth = 128; image.UriSource = new Uri(file); image.EndInit(); image.Freeze();
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        var folder = Path.Combine(store.Folder, "logos"); Directory.CreateDirectory(folder);
        var output = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
        using var stream = File.Create(output); encoder.Save(stream);
        return Path.GetRelativePath(store.Folder, output);
    }
    public ModEntry AddMod(string file, string name, string description, string logo = "", string? catalogId = null, string version = "1.0.0")
    {
        var check = Validation.Mod(file);
        if (store.Data.Mods.Any(x => x.Sha256 == check.Sha256 || catalogId != null && x.Id == catalogId)) throw new InvalidDataException("The mod is already added.");
        var mod = new ModEntry {Id = catalogId ?? Guid.NewGuid().ToString("N"), Name = Validation.Name(name), Description = description.Trim()[..Math.Min(description.Trim().Length, 1000)], Api = check.Api, Sha256 = check.Sha256, Logo = CopyLogo(logo), Version = version};
        var output = store.ModFile(mod); Directory.CreateDirectory(Path.GetDirectoryName(output)!); File.Copy(file, output, true);
        store.Data.Mods.Add(mod); store.Save(); Log?.Invoke("Mod added: " + name); return mod;
    }
    public void Toggle(ModEntry mod)
    {
        if (!mod.Enabled) {
            if (mod.Api == "unknown") throw new InvalidDataException("The DLL was saved to the library. It needs the LeoniX Hot v1 or TheVild v1 API to be enabled.");
            if (Validation.Mod(store.ModFile(mod)).Sha256 != mod.Sha256) throw new InvalidDataException("The DLL changed. Add it again.");
        }
        mod.Enabled = !mod.Enabled; store.Save();
    }
    public string GameDirectory(LauncherEntry entry)
    {
        if (File.Exists(Path.Combine(entry.GameDirectory, "larp.exe"))) return entry.GameDirectory;
        var folder = Path.GetDirectoryName(entry.Path)!;
        if (File.Exists(Path.Combine(folder, "bin", "larp.exe"))) return Path.Combine(folder, "bin");
        if (File.Exists(Path.Combine(folder, "larp.exe"))) return folder;
        throw new InvalidDataException("Set the game folder with larp.exe: Settings → Game launcher.");
    }
    bool starting;
    public bool Start(bool multiplayer, string address = "", bool privateSession = false, uint session = 100000, string password = "", bool create = false, PreparedMods? sessionMods = null)
    {
        if (starting) throw new InvalidOperationException("A launch is already in progress.");
        starting = true;
        try {
            // Свой мультиплеер из «Модов» запускается без обмена модами: состав сессии нужен только встроенному.
            if (multiplayer && sessionMods == null && !store.Data.Mods.Any(x => x.Enabled && IsMultiplayer(x))) throw new InvalidDataException("Get the session mod list through the launcher first.");
            if (multiplayer && sessionMods != null) {
                var actual = sessionMods.Plugins.Select(p => new SessionMod("mod", p.Api, p.Sha256, new FileInfo(p.File).Length));
                if (SessionMods.Fingerprint(actual) != sessionMods.Hash && !(sessionMods.Hash == "" && sessionMods.Plugins.Count == 0))
                    throw new InvalidDataException("The session mod list changed before the launch.");
            }
            var entry = Selected; var checkedFile = Validation.Launcher(entry.Path);
            if (checkedFile.Sha256 != entry.Sha256) {
                if (!Confirm("The launch file changed", entry.Path + "\nCheck its contents. Accept the changes and start?")) return false;
                entry.Sha256 = checkedFile.Sha256; store.Save();
            }
            if (multiplayer) {Validation.Nick(store.Data.Nick); Validation.Address(address); if (privateSession && (session == 0 || password.Length < 4 || System.Text.Encoding.UTF8.GetByteCount(password) > 128)) throw new InvalidDataException("A private session needs a number and a password of 4 to 128 bytes.");}
            var launchPath = entry.Path;
            IReadOnlyList<string> launchArguments = [];
            var process = new ProcessStartInfo {FileName = entry.Path, WorkingDirectory = Path.GetDirectoryName(entry.Path), UseShellExecute = false};
            foreach (var key in process.Environment.Keys.Where(x => x.StartsWith("LEONIX_COOP_") || x == "LEONIX_PLUGINS" || x == "LEONIX_MAP" || x == "LEONIX_MAP_SHA256" || x == "LEONIX_TESTGROUND_KEEP_CONTENT" || x == "LEONIX_ADMIN_DIR" || x.StartsWith("LEONIX_ACCOUNT_") || x.StartsWith("LEONIX_ONLINE_")).ToList()) process.Environment.Remove(key);
            var mods = multiplayer && sessionMods != null ? [] : store.Data.Mods.Where(x => x.Enabled).ToList();
            // Карта с галочкой подключается при любом запуске, в том числе из «Мультиплеера».
            var map = store.Data.Maps.FirstOrDefault(x => x.Enabled);
            if (multiplayer || mods.Count > 0 || map != null) {
                var game = GameDirectory(entry); var loader = Path.Combine(Components, "xinput1_4.dll"); var target = Path.Combine(game, "xinput1_4.dll");
                if (!File.Exists(loader)) throw new FileNotFoundException("The loader was not found. Unpack the whole archive.");
                if (!File.Exists(target) || Validation.Hash(loader) != Validation.Hash(target)) {
                    if (!Confirm("Connect the selected mods to the game?", "Mods and multiplayer need the LeoniX loader. It runs only what is selected in the launcher.\n\nGame folder: " + game + (File.Exists(target) ? "\n\nThe existing xinput1_4.dll will be backed up." : "") + "\n\nWith mods turned off, a normal start stays without them.")) return false;
                    if (File.Exists(target)) File.Copy(target, target + ".backup-" + DateTime.UtcNow.Ticks);
                    File.Copy(loader, target, true);
                }
                var plugins = new List<object>();
                // Свой мультиплеер из «Модов» заменяет встроенный: два сразу в игре не уживаются.
                if (multiplayer && !mods.Any(IsMultiplayer)) {var file = Path.Combine(Components, "LeoniX.Multiplayer.dll"); if (!File.Exists(file)) throw new FileNotFoundException("The multiplayer module was not found."); plugins.Add(new {file, sha256 = Validation.Hash(file), role = "multiplayer"});}
                foreach (var mod in mods) {var file = store.ModFile(mod); var check = Validation.Mod(file); if (check.Sha256 != mod.Sha256 || check.Api == "unknown") throw new InvalidDataException("The mod changed or is incompatible: " + mod.Name); plugins.Add(new {file, sha256 = check.Sha256, role = mod.Api == "thevild-v1" ? "extension" : "mod"});}
                if (multiplayer && sessionMods != null) foreach (var plugin in sessionMods.Plugins) {
                    var check = Validation.Mod(plugin.File);
                    if (check.Sha256 != plugin.Sha256 || check.Api != plugin.Api) throw new InvalidDataException("A host mod changed before the launch.");
                    plugins.Add(new {file = plugin.File, sha256 = plugin.Sha256, role = plugin.Api == "thevild-v1" ? "extension" : "mod"});
                }
                if (map != null) {
                    var maps = new MapService(store);
                    var file = maps.Prepare(map, entry.Path, game);
                    map = store.Data.Maps.First(x => x.Id == map.Id);
                    process.Environment["LEONIX_MAP"] = file;
                    process.Environment["LEONIX_MAP_SHA256"] = map.ModSha256;
                    process.Environment["LEONIX_TESTGROUND_KEEP_CONTENT"] = "1";
                    // Игра начинается в городе; саму карту загружает и выгружает мод переключения по F4.
                    var change = Path.Combine(maps.Engine(), "lxswitch.dll");
                    if (!File.Exists(change)) throw new FileNotFoundException("The launcher has no map module (maps-engine folder). Reinstall the launcher.");
                    plugins.Add(new {file = change, sha256 = Validation.Hash(change), role = "mod"});
                    Log?.Invoke("Map: " + map.Name + " (F4 in game: city / map)");
                    if (maps.BackupSaves(entry.Path) is {} backup) Log?.Invoke("Saves backed up before the map: " + backup);
                }
                Log?.Invoke("Mods to load into the game: " + plugins.Count + (mods.Count > 0 ? " (" + string.Join(", ", mods.Select(x => x.Name)) + ")" : ""));
                AdminControl.RemoveOldSessions(store.Folder);
                var manifest = Path.Combine(store.Folder, "session-" + Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(manifest, JsonSerializer.Serialize(new {schema = 1, plugins}, Store.Json));
                process.Environment["LEONIX_PLUGINS"] = manifest;
                process.Environment["LEONIX_GAME_DIR"] = game;
                process.Environment["LEONIX_ADMIN_DIR"] = AdminControl.CreateSession(store.Folder);
            }
            else Log?.Invoke("No mods are enabled: the game starts without mods.");
            // изолированный загрузчик не подхватывает старый LeoniX.hot.dll при обычном запуске.
            process.Environment["LEONIX_SPLIT"] = "1";
            if (multiplayer) {
                process.Environment["LEONIX_ONLINE_WORLD"] = "1";
                var online = OnlineLaunch.Prepare(entry.Path, store.Folder);
                if (online != null) {
                    launchPath = online.Path;
                    launchArguments = online.Arguments;
                    process.Environment["LEONIX_ONLINE_DATA_DIR"] = online.Data;
                    Log?.Invoke("Separate online saves: " + online.Data);
                } else Log?.Invoke("This launch file does not support a separate online save folder yet.");
                if (sessionMods != null) process.Environment["LEONIX_COOP_MODSET"] = sessionMods.Hash;
                process.Environment["LEONIX_COOP_SERVER"] = address; process.Environment["LEONIX_COOP_NICK"] = store.Data.Nick;
                process.Environment["LEONIX_COOP_SESSION"] = (privateSession ? session : 100000).ToString();
                process.Environment["LEONIX_COOP_PASSWORD"] = privateSession || password != "" ? password : "LeoniX public server game";
                process.Environment["LEONIX_COOP_CREATE"] = !privateSession || create ? "1" : "0"; process.Environment["LEONIX_COOP_PUBLIC"] = "1";
            }
            var extension = Path.GetExtension(launchPath).ToLowerInvariant();
            if (extension == ".ps1") {
                process.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
                foreach (var arg in new[] {"-NoProfile", "-ExecutionPolicy", "Bypass", "-File", launchPath}) process.ArgumentList.Add(arg);
                foreach (var arg in launchArguments) process.ArgumentList.Add(arg);
            } else if (extension is ".bat" or ".cmd") {
                if (launchPath.IndexOfAny(['"', '%', '\r', '\n']) >= 0) throw new InvalidDataException("A BAT/CMD path must not contain quotes or %.");
                process.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                process.Arguments = "/d /s /c \"\"" + launchPath + "\"\"";
            }
            using var child = Process.Start(process) ?? throw new IOException("Could not start the launcher.");
            Log?.Invoke((multiplayer ? "Multiplayer" : "Game") + ": started " + entry.Name);
            return true;
        } finally {starting = false;}
    }
}

// ----- LocalServer -----
// Свой игровой сервер на этом компьютере: тот же leonix_coop_server.py, что и на выделенном сервере.
// Работает, пока открыт лаунчер.
public sealed class LocalServer
{
    Process? process, botProcess;
    public const int BotCount = 5;
    public int Port { get; private set; }
    public string Password { get; private set; } = "";
    // Под каким адресом мастер-сервер внёс нас в общий список; "" — пока не внёс.
    public string PublicAddress { get; private set; } = "";
    public bool Running => process is {HasExited: false};
    // Held while a server runs: one computer (one network card) keeps one server, however many launchers are open.
    Mutex? only;
    public const string AlreadyHosting = "A server is already running on this computer. Only one server is allowed: stop it first.";
    void TakeSlot()
    {
        FreeSlot();
        try {
            only = new Mutex(false, @"Global\LeoniXServer", out var first);
            if (first) return;
        } catch (UnauthorizedAccessException) {} // another Windows user holds it
        FreeSlot();
        throw new InvalidOperationException(AlreadyHosting);
    }
    void FreeSlot() {only?.Dispose(); only = null;}
    public static string Script => Path.Combine(AppContext.BaseDirectory, "server", "leonix_coop_server.py");
    public static string BotScript => Path.Combine(AppContext.BaseDirectory, "server", "leonix_bots.py");

    public async Task Start(string name, int port, int slots, string password, string dataFolder, bool bots = false)
    {
        if (Running) throw new InvalidOperationException("The server is already running.");
        name = name.Trim();
        if (name == "") throw new InvalidDataException("Enter a server name.");
        if (port is < 1024 or > 65535) throw new InvalidDataException("Port: a number from 1024 to 65535.");
        if (slots is < 2 or > 50) throw new InvalidDataException("Slots: from 2 to 50.");
        if (password != "" && !ServerPassword.Valid(password)) throw new InvalidDataException("Password: exactly 6 digits or empty.");
        if (!File.Exists(Script)) throw new FileNotFoundException("Server file not found: " + Script);
        try {using var probe = new UdpClient(port);}
        catch (SocketException) {throw new IOException($"Port {port} is already in use. Choose another one.");}
        var folder = Path.Combine(dataFolder, "server");
        Directory.CreateDirectory(folder);
        TakeSlot();

        var problem = ""; PublicAddress = "";
        // «py» ставится вместе с Python для Windows, «python» — если он есть только в PATH.
        foreach (var python in new[] {"py", "python"}) {
            var start = new ProcessStartInfo(python) {UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8};
            foreach (var argument in new[] {Script, "--port", port.ToString(), "--name", name, "--mode", "freeroam", "--language", "ENG", "--max-members", slots.ToString(), "--max-players", slots.ToString(),
                         "--chat-file", Path.Combine(folder, "chat.jsonl"), "--announce", ServerDirectory.Address})
                start.ArgumentList.Add(argument);
            start.Environment["PYTHONUTF8"] = "1";
            start.Environment["LEONIX_SERVER_PASSWORD"] = password;  // не в командной строке: её видно в списке процессов
            Process started;
            try {started = Process.Start(start)!;}
            catch (Win32Exception) {continue;}
            var errors = new StringBuilder();
            // Журнал сервера идёт в stderr: читаем всегда, иначе он забьёт канал и сервер встанет.
            started.ErrorDataReceived += (_, e) => {
                if (e.Data == null) return;
                var listed = e.Data.IndexOf("listed as ", StringComparison.Ordinal);
                if (listed >= 0) PublicAddress = e.Data[(listed + 10)..].Trim();
                if (errors.Length < 4000) errors.AppendLine(e.Data);
            };
            started.BeginErrorReadLine();
            await Task.Delay(1200);
            if (!started.HasExited) {
                process = started; Port = port; Password = password;
                if (bots) StartBots(python, port, password);
                return;
            }
            started.WaitForExit();
            problem = errors.ToString().Trim().Split('\n')[^1].Trim();
            started.Dispose();
        }
        FreeSlot();
        throw new IOException(problem == "" ? "Python 3 is required: install it from python.org and try again." : "The server did not start: " + problem);
    }

    // Боты — отдельная программа, которая заходит на свой сервер как обычные игроки.
    void StartBots(string python, int port, string password)
    {
        if (!File.Exists(BotScript)) throw new FileNotFoundException("Bot file not found: " + BotScript);
        var start = new ProcessStartInfo(python) {UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true};
        foreach (var argument in new[] {BotScript, "--port", port.ToString(), "--count", BotCount.ToString()}) start.ArgumentList.Add(argument);
        start.Environment["PYTHONUTF8"] = "1";
        start.Environment["LEONIX_SERVER_PASSWORD"] = password;
        botProcess = Process.Start(start);
        if (botProcess == null) return;
        botProcess.ErrorDataReceived += (_, _) => {};  // журнал ботов читаем, чтобы он не забил канал
        botProcess.BeginErrorReadLine();
    }

    public void Stop()
    {
        End(ref botProcess);
        End(ref process);
        FreeSlot();
        PublicAddress = "";
    }
    static void End(ref Process? running)
    {
        if (running == null) return;
        try {if (!running.HasExited) {running.Kill(true); running.WaitForExit(3000);}}
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) {}
        running.Dispose(); running = null;
    }

    // Адрес этого компьютера в домашней сети — его дают друзьям.
    public static string LanAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(x => x.OperationalStatus == OperationalStatus.Up && x.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .Select(x => x.GetIPProperties())
        .Where(x => x.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
        .SelectMany(x => x.UnicastAddresses)
        .Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork)
        .Select(x => x.Address.ToString()).FirstOrDefault() ?? "127.0.0.1";
}

// ----- MachineId -----
// Один номер на компьютер для счётчика онлайна: сколько бы окон лаунчера ни открыли (и сама игра), это один человек.
// Берётся из MAC-адреса сетевой карты; сам адрес никуда не отправляется — только его хеш.
public static class MachineId
{
    public static byte[] Value { get; } = Compute();

    static byte[] Compute()
    {
        string? address = null;
        try {
            string[] skip = ["Virtual", "Hyper-V", "VPN", "TAP-", "Bluetooth", "Wi-Fi Direct"];
            address = NetworkInterface.GetAllNetworkInterfaces()
                .Where(x => x.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                .Where(x => !skip.Any(word => x.Description.Contains(word, StringComparison.OrdinalIgnoreCase)))
                .Select(x => Convert.ToHexString(x.GetPhysicalAddress().GetAddressBytes()))
                .Where(x => x.Length == 12 && x != "000000000000")
                .Order(StringComparer.Ordinal).FirstOrDefault();
        } catch (NetworkInformationException) {}
        var id = SHA256.HashData(Encoding.UTF8.GetBytes("LeoniX online v1 " + (address ?? Environment.MachineName)))[..16];
        id[0] |= 1;  // нулевой номер сервер понимает как «только спросить»
        return id;
    }
}

// ----- Models -----
public class LauncherEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Logo { get; set; } = "";
    public string GameDirectory { get; set; } = "";
}
public class ModEntry
{
    public override string ToString() => Name;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Logo { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Api { get; set; } = "unknown";
    public string Version { get; set; } = "1.0.0";
    public bool Enabled { get; set; }
    // Пути к скомпилированным DLL этого мода: новая сборка подхватывается автоматически.
    public List<string> Sources { get; set; } = [];
    // Когда DLL в последний раз попала в игру.
    public DateTime? InjectedAt { get; set; }
}
// Сборка — именованный набор модов из библиотеки.
public class Preferences
{
    public string Language { get; set; } = "en";
    public bool Animations { get; set; } = true;
    public bool MinimizeOnLaunch { get; set; }
    public string Theme { get; set; } = "dark";
    public bool VoiceOn { get; set; } = true;
    public int VoiceKey { get; set; } = 'K';
    public int VoiceVolume { get; set; } = 100;
    public int MicLevel { get; set; } = 100;
    public string Microphone { get; set; } = "";
    public bool VoiceChanged { get; set; }
}
public class State
{
    public int Schema { get; set; } = 1;
    public List<LauncherEntry> Launchers { get; set; } = [];
    public List<ModEntry> Mods { get; set; } = [];
    public List<MapPack> Maps { get; set; } = [];
    public string Selected { get; set; } = "";
    public string Nick { get; set; } = "";
    public List<string> Servers { get; set; } = [ServerDirectory.Address];
    // Пароли серверов, введённые один раз: адрес → 6 цифр.
    public Dictionary<string, string> ServerPasswords { get; set; } = [];
    public bool ShowLogs { get; set; }
    // Что из leonix_framework уже добавлялось: убранное игроком из библиотеки само не возвращается.
    public List<string> Bundled { get; set; } = [];
    public Preferences Settings { get; set; } = new();
}
public class Store
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public string Folder { get; }
    public State Data { get; private set; } = new();
    public bool Recovered { get; private set; }
    public Store(string folder) { Folder = System.IO.Path.GetFullPath(folder); }
    // В прежних настройках основной сервер записан цифрами: заменяем на имя, пароль переносим.
    static void UseServerName(State state)
    {
        const string old = "144.202.29.74:27015";
        state.Servers = state.Servers.Select(x => x is old or "144.202.29.74" ? ServerDirectory.Address : x).Distinct().ToList();
        if (state.ServerPasswords != null && state.ServerPasswords.Remove(old, out var password)) state.ServerPasswords[ServerDirectory.Address] = password;
    }
    public void Load()
    {
        Directory.CreateDirectory(Folder);
        var file = System.IO.Path.Combine(Folder, "settings.json");
        if (!File.Exists(file)) return;
        try {
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(file), Json) ?? throw new InvalidDataException();
            if (state.Schema != 1 || state.Launchers == null || state.Mods == null || state.Settings == null || state.Servers == null) throw new InvalidDataException();
            if (state.Mods.Any(x => !Validation.ValidId(x.Id))) throw new InvalidDataException("Invalid mod or modpack ID.");
            UseServerName(state);
            Data = state;
        } catch (Exception error) when (error is JsonException or InvalidDataException) {
            File.Copy(file, file + ".invalid-" + DateTime.UtcNow.Ticks);
            Recovered = true;
        }
    }
    public void Save()
    {
        var file = System.IO.Path.Combine(Folder, "settings.json");
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(Data, Json));
        File.Move(file + ".tmp", file, true);
    }
    public string ModFile(ModEntry mod)
    {
        if (!Validation.ValidId(mod.Id)) throw new InvalidDataException("Invalid mod ID.");
        return System.IO.Path.Combine(Folder, "mods", mod.Id, "mod.dll");
    }
}

// ----- NativeNetwork -----
public class ServerInfo
{
    public string Address { get; set; } = "";
    public string Name { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Language { get; set; } = "";
    public int Players { get; set; }
    public int MaxPlayers { get; set; }
    public int Ping { get; set; } = -1;
    public bool Online { get; set; }
}
public static class NativeNetwork
{
    public static Func<string> ComponentDirectory { get; set; } = () => Path.Combine(AppContext.BaseDirectory, "multiplayer");
    public static bool Loaded { get; private set; }
    static NativeNetwork() { NativeLibrary.SetDllImportResolver(typeof(NativeNetwork).Assembly, (name, _, _) => {
        if (name != "LeoniX.Network") return IntPtr.Zero;
        var library = NativeLibrary.Load(Path.Combine(ComponentDirectory(), "LeoniX.Network.dll"));
        Loaded = true;
        return library;
    }); }
    [DllImport("LeoniX.Network", CallingConvention = CallingConvention.Cdecl)] static extern int lx_query([MarshalAs(UnmanagedType.LPUTF8Str)] string address, byte[] output, int size);
    [DllImport("LeoniX.Network", CallingConvention = CallingConvention.Cdecl)] static extern int lx_details([MarshalAs(UnmanagedType.LPUTF8Str)] string address, byte[] output, int size);
    [DllImport("LeoniX.Network", CallingConvention = CallingConvention.Cdecl)] static extern int lx_lobby_start([MarshalAs(UnmanagedType.LPUTF8Str)] string address);
    [DllImport("LeoniX.Network", CallingConvention = CallingConvention.Cdecl)] static extern int lx_lobby_poll(byte[] output, int size);
    [DllImport("LeoniX.Network", CallingConvention = CallingConvention.Cdecl)] static extern void lx_lobby_history(uint before);
    [DllImport("LeoniX.Network", CallingConvention = CallingConvention.Cdecl)] public static extern void lx_lobby_stop();
    static string Read(Func<byte[], int, int> call) { var bytes = new byte[131072]; var count = call(bytes, bytes.Length); if (count < 0) throw new IOException("No reply from the server."); if (count == 0) return "{}"; return Encoding.UTF8.GetString(bytes, 0, count); }
    public static Task<ServerInfo> Query(string address) => Task.Run(() => {
        Validation.Address(address);
        try { var info = JsonSerializer.Deserialize<ServerInfo>(Read((b, n) => lx_query(address, b, n)), Store.Json)!; info.Address = address; return info; }
        catch (IOException) { return new ServerInfo {Address = address, Name = address}; }
    });
    public static Task<JsonElement> Details(string address) => Task.Run(() => JsonSerializer.Deserialize<JsonElement>(Read((b, n) => lx_details(address, b, n))));
    public static void Start(string address) { Validation.Address(address); if (lx_lobby_start(address) == 0) throw new IOException("Could not connect the chat."); }
    public static JsonElement Poll() => JsonSerializer.Deserialize<JsonElement>(Read(lx_lobby_poll));
    public static void History(uint before) => lx_lobby_history(before);
}

// ----- OnlineLaunch -----
public sealed record OnlineScript(string Path, string Data, string SourceData, IReadOnlyList<string> Arguments);

public static class OnlineLaunch
{
    const long SeedLimit = 512L * 1024 * 1024;
    static string Quote(string text) => "'" + text.Replace("'", "''") + "'";
    static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    public static OnlineScript? Prepare(string launcher, string dataFolder)
    {
        var source = Path.GetFullPath(launcher);
        var arguments = new List<string>();
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (extension is ".cmd" or ".bat") {
            var wrapper = File.ReadAllText(source).Trim();
            var match = Regex.Match(wrapper, "\\A@echo off\\r?\\n(?:powershell|powershell.exe) -NoProfile -ExecutionPolicy Bypass -File \"%~dp0launch.ps1\"(?<args>(?: -(?:SeriesS|Intro))*) %\\*\\z", RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            arguments.AddRange(match.Groups["args"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            source = Path.Combine(Path.GetDirectoryName(source)!, "launch.ps1");
        } else if (extension != ".ps1") return null;
        if (!File.Exists(source) || new FileInfo(source).Length > 1024 * 1024) return null;
        var text = File.ReadAllText(source, new UTF8Encoding(false, true));
        const string marker = @"(?im)^\$env:LARP_DATA_DIR = Join-Path \$runtimeDirectory 'data'\r?$";
        var assignment = Regex.Match(text, @"(?im)^\$runtimeDirectory = '(?<path>(?:[^'\r\n]|'')+)'\r?$");
        if (!assignment.Success || Regex.Matches(text, marker).Count != 1 ||
            !text.Contains("Start-Process", StringComparison.OrdinalIgnoreCase) || !text.Contains("larp.exe", StringComparison.OrdinalIgnoreCase)) return null;
        var roots = Regex.Matches(text, @"(?i)\$PSScriptRoot\b").Count;
        if (roots != Regex.Matches(text, @"(?i)Join-Path \$PSScriptRoot\b").Count) return null;
        var runtime = assignment.Groups["path"].Value.Replace("''", "'");
        if (!Path.IsPathFullyQualified(runtime)) return null;
        runtime = Path.GetFullPath(runtime);
        var profile = Path.Combine(Path.GetFullPath(dataFolder), "online", "local", Digest(runtime.ToUpperInvariant()));
        var data = Path.Combine(profile, "data");
        var sourceData = Path.Combine(runtime, "data");
        Directory.CreateDirectory(profile);
        if (!Directory.Exists(data)) Seed(sourceData, data);
        text = Regex.Replace(text, @"(?i)Join-Path \$PSScriptRoot\b", _ => "Join-Path " + Quote(Path.GetDirectoryName(source)!));
        text = Regex.Replace(text, marker, _ => "$env:LARP_DATA_DIR = " + Quote(data));
        var generated = Path.Combine(profile, "launch-" + Digest(text) + ".ps1");
        if (!File.Exists(generated) || File.ReadAllText(generated, new UTF8Encoding(false, true)) != text) {
            var temporary = generated + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, text, new UTF8Encoding(true));
            File.Move(temporary, generated, true);
        }
        return new OnlineScript(generated, data, sourceData, arguments);
    }

    static void Seed(string source, string destination)
    {
        var staging = destination + ".seed-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        long copied = 0;
        if (Directory.Exists(source)) {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("The game data folder must not be a link.");
            foreach (var title in Directory.EnumerateDirectories(source)) {
                if ((File.GetAttributes(title) & FileAttributes.ReparsePoint) != 0 || !Regex.IsMatch(Path.GetFileName(title), @"\A[0-9A-Fa-f]{8}\z")) continue;
                var target = Path.Combine(staging, Path.GetFileName(title));
                Directory.CreateDirectory(target);
                var settings = Path.Combine(title, "settings.ini");
                if (File.Exists(settings)) CopyFile(settings, Path.Combine(target, "settings.ini"), ref copied);
                foreach (var kind in new[] {"saves", "storage"}) {
                    var folder = Path.Combine(title, kind);
                    if (Directory.Exists(folder)) CopyTree(folder, Path.Combine(target, kind), ref copied);
                }
            }
        }
        Directory.Move(staging, destination);
    }

    internal static void CopyTree(string source, string destination, ref long copied)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("A save must not point to another folder.");
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source)) CopyFile(file, Path.Combine(destination, Path.GetFileName(file)), ref copied);
        foreach (var folder in Directory.EnumerateDirectories(source)) CopyTree(folder, Path.Combine(destination, Path.GetFileName(folder)), ref copied);
    }

    static void CopyFile(string source, string destination, ref long copied)
    {
        var info = new FileInfo(source);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("A save file must not be a link.");
        copied += info.Length;
        if (copied > SeedLimit) throw new InvalidDataException("The save copy is over 512 MB. Move the save you need to a separate online profile.");
        File.Copy(source, destination);
    }
}

// ----- ServerDirectory -----
// Список игровых серверов для вкладки «Интернет». Мастер-сервер (leonix_coop_server.py --master) принимает отметки
// серверов, созданных игроками, и отдаёт их адреса. Он и сам обычный игровой сервер.
public static class ServerDirectory
{
    public const string Host = "play.leonix-multiplayer.com";
    public const int Port = 27015;
    public static string Address => $"{Host}:{Port}";

    public static async Task<List<string>> Load(string host = Host, int port = Port)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(host, port);
        // QUERY 6; запрос дополнен до 1200 байт: ответ не бывает больше запроса.
        var request = new byte[1200];
        "LXC1"u8.CopyTo(request); request[4] = 6; request[5] = 6;
        for (var attempt = 0; attempt < 3; attempt++) {
            await udp.SendAsync(request);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try {
                var found = Parse((await udp.ReceiveAsync(timeout.Token)).Buffer);
                if (found != null) return host == Host ? await Named(found) : found;
            } catch (OperationCanceledException) {}
        }
        throw new IOException("The list server is not answering.");
    }

    // Основной сервер приходит в списке цифрами: показываем его по имени и без повтора.
    static async Task<List<string>> Named(List<string> found)
    {
        try {
            var own = (await Dns.GetHostAddressesAsync(Host)).Select(x => $"{x}:{Port}").ToHashSet();
            return found.Select(x => own.Contains(x) ? Address : x).Distinct().ToList();
        } catch (SocketException) {return found;}
    }

    // Сколько людей сейчас в LeoniX (лаунчер или игра отмечаются на мастер-сервере); null — не ответил.
    public static async Task<int?> Online(string host = Host, int port = Port)
    {
        try {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Connect(host, port);
            // QUERY 3 с номером компьютера: открытый лаунчер тоже в счёте, но один компьютер — один раз.
            var request = new byte[32];
            "LXC1"u8.CopyTo(request); request[4] = 6; request[5] = 3;
            MachineId.Value.CopyTo(request, 6);
            await udp.SendAsync(request);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var reply = (await udp.ReceiveAsync(timeout.Token)).Buffer;
            if (reply.Length < 9 || !reply.AsSpan(0, 4).SequenceEqual("LXC1"u8) || reply[4] != 0x89) return null;
            return (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(5)), int.MaxValue);
        } catch (Exception error) when (error is OperationCanceledException or SocketException) {return null;}
    }

    // Пинг игроков сервера по порядку ников (QUERY 7). Пусто — сервер старой версии или не ответил.
    public static async Task<List<(string Nick, int Ping)>> Pings(string address)
    {
        var found = new List<(string, int)>();
        var colon = address.LastIndexOf(':');
        var port = Port;
        if (colon > 0 && !int.TryParse(address[(colon + 1)..], out port)) return found;
        try {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Connect(colon > 0 ? address[..colon] : address, port);
            var request = new byte[1200];
            "LXC1"u8.CopyTo(request); request[4] = 6; request[5] = 7;
            await udp.SendAsync(request);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var reply = (await udp.ReceiveAsync(timeout.Token)).Buffer;
            if (reply.Length < 6 || !reply.AsSpan(0, 4).SequenceEqual("LXC1"u8) || reply[4] != 0x96) return found;
            // PINGS: count, count × (len u8 + ник UTF-8, пинг u16; 65535 — неизвестен).
            for (int at = 6, left = reply[5]; left > 0 && at < reply.Length; left--) {
                int length = reply[at++];
                if (at + length + 2 > reply.Length) break;
                var nick = System.Text.Encoding.UTF8.GetString(reply, at, length); at += length;
                var ping = BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(at)); at += 2;
                found.Add((nick, ping == ushort.MaxValue ? -1 : ping));
            }
        } catch (Exception error) when (error is OperationCanceledException or SocketException or ArgumentException) {}
        return found;
    }

    // SERVERS: "LXC1", 0x95, count, count × (IPv4, port u16).
    static List<string>? Parse(byte[] reply)
    {
        if (reply.Length < 6 || !reply.AsSpan(0, 4).SequenceEqual("LXC1"u8) || reply[4] != 0x95 || reply.Length < 6 + reply[5] * 6) return null;
        var found = new List<string>();
        for (var at = 6; at < 6 + reply[5] * 6; at += 6)
            found.Add($"{new IPAddress(reply.AsSpan(at, 4))}:{BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(at + 4))}");
        return found.Distinct().ToList();
    }
}

// ----- ServerPassword -----
// Проверка пароля сервера до запуска игры: пробуем войти в общую игру так же, как мод, и сразу выходим.
public static class ServerPassword
{
    const uint PublicSession = 100000;
    public static bool Valid(string code) => code.Length == 6 && code.All(char.IsAsciiDigit);

    public static async Task<bool> Check(string address, string password)
    {
        var colon = address.LastIndexOf(':');
        var host = colon > 0 ? address[..colon] : address;
        var port = colon > 0 ? int.Parse(address[(colon + 1)..]) : 27015;
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(host, port);
        // CREATE: "LXC1", 0x01, номер сессии, проверочный хеш пароля.
        var request = new byte[41];
        "LXC1"u8.CopyTo(request); request[4] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(5), PublicSession);
        Convert.FromHexString(SessionMods.Verifier(PublicSession, password)).CopyTo(request, 9);
        for (var attempt = 0; attempt < 3; attempt++) {
            await udp.SendAsync(request);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try {
                while (true) {
                    var reply = (await udp.ReceiveAsync(timeout.Token)).Buffer;
                    if (reply.Length < 6 || !reply.AsSpan(0, 4).SequenceEqual("LXC1"u8)) continue;
                    if (reply[4] == 0x81 && reply.Length >= 10) {
                        var leave = new byte[10];
                        "LXC1"u8.CopyTo(leave); leave[4] = 0x05;
                        BinaryPrimitives.WriteUInt32LittleEndian(leave.AsSpan(5), PublicSession);
                        leave[9] = reply[9];
                        await udp.SendAsync(leave);
                        return true;
                    }
                    if (reply[4] != 0x82) continue;
                    if (reply[5] == 2) return false;
                    throw new IOException(reply[5] is 3 or 6 ? "The server is full." : "Too many attempts. Wait a moment.");
                }
            } catch (OperationCanceledException) {}
        }
        throw new IOException("The server is not answering.");
    }
}

// ----- SessionMods -----
public record SessionMod(string Name, string Api, string Sha256, long Size);
public record SessionPlugin(string File, string Sha256, string Api);
public record PreparedMods(string Hash, List<SessionPlugin> Plugins);

public sealed class SessionMods(Store store)
{
    const long FileMax = 64 * 1024 * 1024, PackMax = 256 * 1024 * 1024;
    public static string Fingerprint(IEnumerable<SessionMod> mods) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.ASCII.GetBytes(string.Join("\n", mods.Select(m => m.Sha256).Order(StringComparer.Ordinal)))));
    public static string Verifier(uint session, string password)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes("LeoniX coop v1 " + session), 20000, HashAlgorithmName.SHA256, 32);
        try {return Convert.ToHexStringLower(SHA256.HashData([..key, ..Encoding.ASCII.GetBytes("LeoniX coop verifier")]));}
        finally {CryptographicOperations.ZeroMemory(key);}
    }
    public static List<SessionMod> Parse(JsonElement element)
    {
        var mods = element.Deserialize<List<SessionMod>>(Store.Json) ?? throw new InvalidDataException("The host mod list is missing.");
        if (mods.Count > 31 || mods.Any(m => m == null) || mods.Select(m => m.Sha256).Distinct().Count() != mods.Count)
            throw new InvalidDataException("Invalid host mod list.");
        foreach (var mod in mods) {
            if (mod.Name == null) throw new InvalidDataException("A host mod has no name.");
            Validation.Name(mod.Name);
            if (mod.Size <= 0 || mod.Size > FileMax || !HashValid(mod.Sha256) || mod.Api is not ("leonix-hot-v1" or "thevild-v1"))
                throw new InvalidDataException("Unsupported host mod: " + mod.Name);
        }
        if (mods.Sum(m => m.Size) > PackMax) throw new InvalidDataException("The host mod set is over 256 MB.");
        return mods;
    }
    static bool HashValid(string value) => value is {Length: 64} && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    static bool Verified(string file, SessionMod mod)
    {
        if (!File.Exists(file) || new FileInfo(file).Length != mod.Size) return false;
        try {
            var check = Validation.Mod(file);
            return check.Sha256 == mod.Sha256 && check.Api == mod.Api;
        } catch (Exception error) when (error is InvalidDataException or IOException) {return false;}
    }
    public async Task<PreparedMods?> Prepare(string address, uint session, string password, bool create, Func<string, string, bool> confirm)
    {
        Validation.Address(address);
        var details = await NativeNetwork.Details(address);
        var rules = details.GetProperty("rules").EnumerateArray().ToList();
        if (!rules.Any(r => r.GetProperty("key").GetString() == "version")) throw new IOException("The server is not answering.");
        if (!rules.Any(r => r.GetProperty("key").GetString() == "mod_packs" && r.GetProperty("value").GetString() == "1")) {
            if (store.Data.Mods.Any(m => m.Enabled) && !confirm("Server without mod exchange", "This server is not updated for host mods yet. Join without extra mods?")) return null;
            return new("", []);
        }
        var verifier = Verifier(session, password);
        var local = new Dictionary<string, string>();
        var selected = new List<SessionMod>();
        foreach (var mod in store.Data.Mods.Where(m => m.Enabled)) {
            var file = store.ModFile(mod);
            var check = Validation.Mod(file);
            if (check.Sha256 != mod.Sha256 || check.Api is not ("leonix-hot-v1" or "thevild-v1"))
                throw new InvalidDataException("The mod changed or is incompatible: " + mod.Name);
            if (local.TryAdd(mod.Sha256, file)) selected.Add(new(mod.Name, mod.Api, mod.Sha256, new FileInfo(file).Length));
        }
        using var response = await Exchange(address, new {op = "prepare", session, verifier, create, mods = selected});
        var root = response.RootElement;
        var mods = Parse(root.GetProperty("mods"));
        var hash = root.GetProperty("hash").GetString();
        if (hash != Fingerprint(mods)) throw new InvalidDataException("The host mod list is damaged.");
        if (root.TryGetProperty("token", out var tokenElement)) {
            var token = tokenElement.GetString();
            foreach (var item in root.GetProperty("missing").EnumerateArray()) {
                var digest = item.GetString()!;
                if (!local.TryGetValue(digest, out var file)) throw new InvalidDataException("A host mod file is missing.");
                using var uploaded = await Exchange(address, new {op = "upload", session, verifier, token, sha256 = digest}, upload: file);
            }
            using var committed = await Exchange(address, new {op = "commit", session, verifier, token});
        }
        var paths = new Dictionary<string, string>();
        var missing = new List<SessionMod>();
        foreach (var mod in mods) {
            var installed = store.Data.Mods.FirstOrDefault(m => m.Sha256 == mod.Sha256);
            var file = installed != null ? store.ModFile(installed) : Path.Combine(store.Folder, "session-mods", mod.Sha256 + ".dll");
            if (Verified(file, mod)) paths[mod.Sha256] = file;
            else missing.Add(mod);
        }
        if (missing.Count > 0) {
            var text = "Host mods are needed to join:\n\n" + string.Join("\n", missing.Select(m => $"{m.Name} · {m.Size / 1048576d:F1} MB")) +
                "\n\nDownload them from the selected server and use them in this session?";
            if (!confirm("Download host mods?", text)) return null;
        }
        var cache = Path.Combine(store.Folder, "session-mods");
        Directory.CreateDirectory(cache);
        foreach (var mod in missing) {
            var file = Path.Combine(cache, mod.Sha256 + ".dll");
            var temp = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".dll");
            try {
                using var downloaded = await Exchange(address, new {op = "download", session, verifier, sha256 = mod.Sha256}, download: temp, size: mod.Size);
                if (!Verified(temp, mod)) throw new InvalidDataException("Host mod checksum or API mismatch: " + mod.Name);
                File.Move(temp, file, true);
                paths[mod.Sha256] = file;
            } finally {if (File.Exists(temp)) File.Delete(temp);}
        }
        return new(hash, mods.Select(m => new SessionPlugin(paths[m.Sha256], m.Sha256, m.Api)).ToList());
    }
    static async Task<JsonDocument> Exchange(string address, object request, string? upload = null, string? download = null, long size = 0)
    {
        var parts = address.Split(':');
        var port = parts.Length > 1 ? int.Parse(parts[1]) : 27015;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var client = new TcpClient();
        try {
            await client.ConnectAsync(parts[0], port, cancel.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await using var stream = client.GetStream();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Store.Json);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
            await stream.WriteAsync(header, cancel.Token);
            await stream.WriteAsync(bytes, cancel.Token);
            if (upload != null) {
                await using var source = File.OpenRead(upload);
                await source.CopyToAsync(stream, cancel.Token);
            }
            await stream.ReadExactlyAsync(header, cancel.Token);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is <= 0 or > 65536) throw new InvalidDataException("Invalid mod exchange reply.");
            bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, cancel.Token);
            var response = JsonDocument.Parse(bytes);
            if (!response.RootElement.GetProperty("ok").GetBoolean()) {
                var error = response.RootElement.GetProperty("error").GetString();
                response.Dispose();
                throw new InvalidDataException("The server refused the mod exchange. Check the session, the password and that the host is ready. " + error);
            }
            if (download != null) {
                if (response.RootElement.GetProperty("size").GetInt64() != size) {response.Dispose(); throw new InvalidDataException("Invalid host mod size.");}
                await using var target = File.Create(download);
                var buffer = new byte[65536];
                for (long remaining = size; remaining > 0;) {
                    var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancel.Token);
                    if (count == 0) {response.Dispose(); throw new EndOfStreamException("The host mod download was interrupted.");}
                    await target.WriteAsync(buffer.AsMemory(0, count), cancel.Token);
                    remaining -= count;
                }
            }
            return response;
        } catch (Exception error) when (error is SocketException or TimeoutException or OperationCanceledException) {
            throw new IOException("Mod exchange is unavailable. The server needs a new LeoniX relay and an open TCP port " + port + ".", error);
        }
    }
}

// ----- Validation -----
public static class Validation
{
    public record CheckedFile(string Sha256, string Api);
    public static bool ValidId(string id) => Regex.IsMatch(id, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,79}$") && id != "." && id != "..";
    public static string Name(string text, int max = 80)
    {
        text = text.Trim();
        if (text.Length == 0 || text.Length > max || text.Any(char.IsControl)) throw new InvalidDataException("Enter a name of a suitable length.");
        return text;
    }
    public static string Hash(string file) { using var stream = File.OpenRead(file); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
    // Empty, "Player" or a name that was handed out automatically: the player has not chosen one yet.
    public static bool NeedsNick(string nick) => nick.Trim() == "" || System.Text.RegularExpressions.Regex.IsMatch(nick.Trim(), @"^player(_\d{5})?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    public const string OwnNick = "Come up with your own nickname.";
    public static string Nick(string nick)
    {
        nick = Name(nick, 24);
        if (Encoding.UTF8.GetByteCount(nick) > 24) throw new InvalidDataException("Nickname: 24 bytes at most (up to 12 Cyrillic letters).");
        return nick;
    }
    public static void Address(string text)
    {
        var match = Regex.Match(text, @"^([a-zA-Z0-9](?:[a-zA-Z0-9.-]{0,251}[a-zA-Z0-9])?)(?::(\d{1,5}))?$");
        if (!match.Success || (match.Groups[2].Success && (!int.TryParse(match.Groups[2].Value, out var port) || port < 1 || port > 65535))) throw new InvalidDataException("Address: host or host:port.");
    }
    public static CheckedFile Launcher(string file)
    {
        if (!Path.IsPathFullyQualified(file) || file.StartsWith(@"\\")) throw new InvalidDataException("Choose a local file.");
        var extension = Path.GetExtension(file).ToLowerInvariant();
        if (!new[] {".exe", ".bat", ".cmd", ".ps1"}.Contains(extension)) throw new InvalidDataException("EXE, BAT, CMD and PS1 are supported.");
        var info = new FileInfo(file);
        if (!info.Exists || info.Length == 0 || info.Length > 512L * 1024 * 1024) throw new InvalidDataException("The file is empty or too large.");
        var bytes = File.ReadAllBytes(file);
        if (extension == ".exe") {
            var pe = Pe(bytes);
            if ((U16(bytes, pe + 22) & 0x2000) != 0) throw new InvalidDataException("This is a DLL, not an application.");
        } else {
            if (bytes.Length > 4 * 1024 * 1024) throw new InvalidDataException("The script is over 4 MB.");
            var text = File.ReadAllText(file);
            if (text.Contains('\0') || Regex.IsMatch(text, @"<\s*(!doctype|html|script)\b", RegexOptions.IgnoreCase)) throw new InvalidDataException("A text script was expected.");
            var code = string.Join('\n', text.Split('\n').Where(line => !Regex.IsMatch(line, @"^\s*(#|rem\b|::)", RegexOptions.IgnoreCase)));
            if (!Regex.IsMatch(code, @"\.(exe|bat|cmd|ps1)\b|\b(Start-Process|powershell|pwsh|call|start)\b", RegexOptions.IgnoreCase)) throw new InvalidDataException("No command that starts an application was found.");
            if (Regex.IsMatch(code, @"https?://", RegexOptions.IgnoreCase) && !Regex.IsMatch(code, @"\.(exe|bat|cmd|ps1)\b", RegexOptions.IgnoreCase)) throw new InvalidDataException("The script opens a link instead of an application.");
        }
        return new(Hash(file), "launcher");
    }
    static ushort U16(byte[] bytes, int at) { if (at < 0 || at > bytes.Length - 2) throw new InvalidDataException("The PE header is damaged."); return BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at)); }
    static uint U32(byte[] bytes, int at) { if (at < 0 || at > bytes.Length - 4) throw new InvalidDataException("The PE header is damaged."); return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)); }
    static int Pe(byte[] bytes)
    {
        if (bytes.Length < 256 || bytes[0] != 'M' || bytes[1] != 'Z') throw new InvalidDataException("The file is not a Windows PE.");
        var offset = checked((int)U32(bytes, 0x3c));
        if (offset < 64 || offset > bytes.Length - 256 || U32(bytes, offset) != 0x4550) throw new InvalidDataException("The PE header is damaged.");
        return offset;
    }
    public static CheckedFile Mod(string file)
    {
        if (Path.GetExtension(file).ToLowerInvariant() != ".dll") throw new InvalidDataException("Select a DLL.");
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > 256L * 1024 * 1024) throw new InvalidDataException("The DLL was not found or is over 256 MB.");
        var bytes = File.ReadAllBytes(file); var pe = Pe(bytes);
        if (U16(bytes, pe + 4) != 0x8664 || (U16(bytes, pe + 22) & 0x2000) == 0 || U16(bytes, pe + 24) != 0x20b) throw new InvalidDataException("A Windows x64 DLL is required.");
        var sectionStart = pe + 24 + U16(bytes, pe + 20);
        int Rva(uint address, uint length = 1) {
            for (var i = 0; i < U16(bytes, pe + 6); i++) {
                var at = sectionStart + i * 40; var start = U32(bytes, at + 12); var size = U32(bytes, at + 16); var raw = U32(bytes, at + 20);
                if (address >= start && length <= size && address - start <= size - length && (ulong)raw + address - start + length <= (ulong)bytes.Length) return checked((int)(raw + address - start));
            }
            throw new InvalidDataException("The export table is damaged.");
        }
        var names = new HashSet<string>(); var exports = U32(bytes, pe + 24 + 112);
        if (exports != 0) {
            var table = Rva(exports, 40); var count = U32(bytes, table + 24);
            if (count > 65536) throw new InvalidDataException("Too many DLL exports.");
            if (count > 0) {
                var list = Rva(U32(bytes, table + 32), count * 4);
                for (var i = 0; i < count; i++) {
                    var at = Rva(U32(bytes, list + i * 4)); var end = Array.IndexOf(bytes, (byte)0, at);
                    if (end >= at && end - at < 200) names.Add(Encoding.ASCII.GetString(bytes, at, end - at));
                }
            }
        }
        var api = names.Contains("TheVild_GetModV1") ? "thevild-v1" : new[] {"leonixHotAttach", "leonixHotStop", "leonixHotStopped"}.All(names.Contains) ? "leonix-hot-v1" : "unknown";
        return new(Hash(file), api);
    }
}
}

// ==================== Main window ====================
namespace LeoniX
{
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Diagnostics;
using Microsoft.Win32;
using LeoniX.Services;
using Validation = LeoniX.Services.Validation;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Text.Json;
using System.Windows.Input;
using System.IO;
using System.Globalization;

// ----- MainWindow.xaml -----
public partial class MainWindow : Window
{
    readonly Store store;
    readonly LaunchService launch;
    readonly DispatcherTimer toastTimer = new() {Interval = TimeSpan.FromSeconds(6)};
    readonly DispatcherTimer chatTimer = new() {Interval = TimeSpan.FromMilliseconds(450)};
    int page = 2, tab;
    bool refreshing, lobbyActive;
    List<ServerInfo> servers = [];
    string selectedServer = "";
    StackPanel? chatLines;
    TextBlock? chatStatus;
    readonly SortedDictionary<uint, ChatLine> messages = [];
    record ChatLine(uint Time, string Nick, string Text);
    uint firstHistory;
    string T(string en) => Languages.Text(store.Data.Settings.Language, en);
    static Brush C(string value) => new SolidColorBrush(Theme.Map(value));
    public MainWindow()
    {
        InitializeComponent();
        InitializeWindowBounds();
        PageBackdrop.Source = BackdropArt.Source;
        var dataRoot = Environment.GetEnvironmentVariable("LEONIX_DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory, "data");
        store = new Store(dataRoot); store.Load();
        Theme.Light = store.Data.Settings.Theme == "light"; Theme.Apply();
        launch = new LaunchService(store) {Log = Log, Confirm = Confirm};
        try {FontFamily = new FontFamily(new Uri("pack://application:,,,/"), "./assets/#Manrope");} catch { }
        toastTimer.Tick += (_, _) => {ToastPanel.Visibility = Visibility.Collapsed; toastTimer.Stop();};
        chatTimer.Tick += (_, _) => PollChat();
        Closed += (_, _) => {chatTimer.Stop(); if (lobbyActive) NativeNetwork.lx_lobby_stop(); localServer.Stop();};
        Loaded += (_, _) => {
            AdminControl.RemoveOldSessions(store.Folder);
            TrimLog();
            AddMultiplayerOnFirstRun();
            AddBundled();
            if (store.Data.Nick != "" && Validation.NeedsNick(store.Data.Nick)) {store.Data.Nick = ""; store.Save();}
            selectFirst = true;
            Render(); Log(T("LeoniX is ready."));
            _ = RunAsync(() => RefreshList());
            _ = WatchOnline();
            StartListRefresh();
            if (!Environment.GetCommandLineArgs().Contains("--smoke-test")) _ = RunAsync(() => CheckForUpdates(true));
            StartHotReload();
            if (store.Recovered) Toast(T("Invalid settings were backed up."));
            if (Environment.GetCommandLineArgs().Contains("--smoke-test")) {var timer = new DispatcherTimer {Interval = TimeSpan.FromSeconds(3)}; timer.Tick += (_, _) => Close(); timer.Start();}
        };
    }
    void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void MaximizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void CloseClick(object sender, RoutedEventArgs e) => Close();
    void TrimLog()
    {
        try {
            var file = Path.Combine(store.Folder, "launcher.log");
            if (File.Exists(file) && new FileInfo(file).Length > 256 * 1024) File.WriteAllLines(file, File.ReadLines(file).TakeLast(500).ToList());
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    void Log(string text)
    {
        try {File.AppendAllText(Path.Combine(store.Folder, "launcher.log"), DateTimeOffset.Now.ToString("O") + "  " + text + Environment.NewLine);} catch { }
        Dispatcher.BeginInvoke(ShowLog);
    }
    int? totalOnline;
    async Task WatchOnline()
    {
        // Игра, запущенная отсюда, отмечается тем же номером и не считается вторым человеком.
        Environment.SetEnvironmentVariable("LEONIX_MACHINE_ID", Convert.ToHexString(MachineId.Value));
        while (true) {
            totalOnline = await ServerDirectory.Online();
            ShowOnline();
            await Task.Delay(TimeSpan.FromSeconds(20));
        }
    }
    void ShowOnline()
    {
        OnlinePill.Visibility = totalOnline == null ? Visibility.Collapsed : Visibility.Visible;
        OnlineText.Text = T($"LeoniX online: {totalOnline}");
    }
    void ShowLog()
    {
        try {
            var file = Path.Combine(store.Folder, "launcher.log");
            LogBox.Text = !File.Exists(file) ? "The log is empty." : string.Join(Environment.NewLine, File.ReadLines(file).TakeLast(60).Select(line => {
                var cut = line.IndexOf("  ", StringComparison.Ordinal);
                return cut > 0 && DateTimeOffset.TryParse(line[..cut], out var at) ? at.ToString("HH:mm:ss") + " " + line[(cut + 2)..] : line;
            }));
            LogBox.ScrollToEnd();
        } catch (IOException) { }
    }
    void Toast(string text) {ToastText.Text = text; ToastPanel.Visibility = Visibility.Visible; toastTimer.Stop(); toastTimer.Start();}
    void Run(Action action) {try {action();} catch (Exception error) {Log(error.Message); Toast(error.Message);}}
    async Task RunAsync(Func<Task> action) {try {await action();} catch (Exception error) {Log(error.Message); Toast(error.Message);}}
    TextBlock Text(string value, double size = 12, string color = "#B8A5C3", bool bold = false) => new() {Text = value, FontSize = size, Foreground = C(color), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal};
    Button Button(string label, Action action, bool primary = false)
    {
        var button = new Button {Content = label, HorizontalAlignment = HorizontalAlignment.Left, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center};
        if (primary) {button.Background = (Brush)FindResource("Accent"); button.Foreground = C("#2D172C"); button.BorderBrush = C("#EFA3BA"); button.FontWeight = FontWeights.SemiBold;}
        button.Click += (_, _) => Run(action); return button;
    }
    static StackPanel Vertical(params UIElement[] children) {var panel = new StackPanel(); foreach (var child in children) panel.Children.Add(child); return panel;}
    UIElement Logo(string relative, int size = 48)
    {
        var border = new Border {Width = size, Height = size, CornerRadius = new CornerRadius(0), Background = C("#E4DFEB"), BorderThickness = new Thickness(0), Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center};
        try {if (relative != "") {var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.UriSource = new Uri(Path.Combine(store.Folder, relative)); image.EndInit(); border.Child = new Image {Source = image, Stretch = Stretch.Uniform}; return border;}} catch { }
        border.Child = new TextBlock {Text = "?", FontSize = size * .46, Foreground = C("#79717F"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center}; return border;
    }
    TextBlock Note(string value) {var text = Text(value, 11, "#B8A9C7"); text.LineHeight = 18; text.Margin = new Thickness(0, 12, 0, 13); return text;}
    Border Surface(UIElement child, double padding = 22) => new() {Child = child, Padding = new Thickness(padding), Background = C("#BA15111F"), BorderBrush = C(MpBorder), BorderThickness = new Thickness(Theme.Light ? 1 : 0), CornerRadius = new CornerRadius(12)};
    TextBox Field(StackPanel parent, string name, string value = "", bool multiline = false)
    {
        var label = Text(name, 11, "#BDA7CB"); label.Margin = new Thickness(0, 0, 0, 7); parent.Children.Add(label);
        var box = new TextBox {Text = value, Margin = new Thickness(0, 0, 0, 16), AcceptsReturn = multiline, MinHeight = multiline ? 75 : 0, MaxLength = multiline ? 1000 : 32767}; parent.Children.Add(box); return box;
    }
    void Dialog(string title, Action<StackPanel, Window, Button> build, string? submit = null)
    {
        var dialog = new Window {Title = title, Owner = this, Width = 490, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None, AllowsTransparency = true, ShowInTaskbar = false, MaxHeight = Math.Max(300, SystemParameters.WorkArea.Height - 40), Background = Brushes.Transparent, FontFamily = FontFamily};
        var root = new StackPanel {Margin = new Thickness(25)}; var heading = Text(title, 21, "#F5E8F5", true); heading.Margin = new Thickness(0, 0, 0, 25); root.Children.Add(heading);
        var body = new StackPanel(); root.Children.Add(body); var footer = new StackPanel {Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0)};
        var cancel = Button(T("Cancel"), () => dialog.Close()); cancel.Margin = new Thickness(0, 0, 8, 0); var save = Button(submit ?? T("Save"), () => { }, true); footer.Children.Add(cancel); footer.Children.Add(save); root.Children.Add(footer);
        heading.MouseLeftButtonDown += (_, _) => dialog.DragMove();
        dialog.PreviewKeyDown += (_, e) => {if (e.Key == System.Windows.Input.Key.Escape) {dialog.Close(); e.Handled = true;}};
        build(body, dialog, save); dialog.Content = new Border {Background = C("#191220"), CornerRadius = new CornerRadius(12), BorderBrush = C("#69526E"), BorderThickness = new Thickness(1), Padding = new Thickness(1), Child = new ScrollViewer {Content = root}}; dialog.ShowDialog();
    }
    string? Pick(string filter, string title)
    {
        var picker = new OpenFileDialog {Filter = filter, Title = title, CheckFileExists = true}; return picker.ShowDialog(this) == true ? picker.FileName : null;
    }
    void Render()
    {
        ShowOnline();
        Tabs.Children.Clear();
        Tabs.HorizontalAlignment = HorizontalAlignment.Left;
        Tabs.Margin = new Thickness(14, 0, 0, 0);
        if (page != 2) Tabs.Children.Add(TopTabs());
        var referenceSurface = page == 3 && tab == 0;
        ContentInset.Padding = referenceSurface ? new Thickness(0) : new Thickness(30, 28, 30, 25);
        PageScroller.VerticalScrollBarVisibility = referenceSurface ? ScrollBarVisibility.Disabled : page == HostPageIndex ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        PageBackdrop.Visibility = Visibility.Visible;
        BackdropShade.Visibility = Visibility.Visible;
        BackdropShade.Background = C(page == 3 ? "#6B0D091A" : "#8C0D091A");
        // У мультиплеера своя шапка и сплошной тёмный фон.
        ((Grid)Tabs.Parent).RowDefinitions[0].Height = new GridLength(page == 2 ? 0 : 58);
        Tabs.Visibility = page == 2 ? Visibility.Collapsed : Visibility.Visible;
        PageBackdrop.Source = Theme.Light ? BackdropArt.LightSource : BackdropArt.Source;
        if (page == 2) {ContentInset.Padding = new Thickness(14, 6, 14, 10); BackdropShade.Background = C("#800D091A");}
        if (page == 4) ContentInset.Padding = new Thickness(14, 8, 14, 14); // Settings fills the window
        if (page == HostPageIndex) {ContentInset.Padding = new Thickness(14, 6, 14, 14); BackdropShade.Background = C("#800D091A");}
        if (Theme.Light) BackdropShade.Background = Brushes.Transparent;
        multiplayerRoot = null;
        serverRows = null;
        chatLines = null;
        chatStatus = null;
        PageContent.Content = page switch {2 => MultiplayerPage(), 4 => SettingsPage(), 5 => AboutPage(), HostPageIndex => HostPage(), _ => ModsPage()};
        if (store.Data.Settings.Animations) {
            PageContent.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            ((TranslateTransform)PageContent.RenderTransform).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(5, 0, TimeSpan.FromMilliseconds(180)) {EasingFunction = new QuadraticEase {EasingMode = EasingMode.EaseOut}});
        }
    }
    Button ReferenceButton(UIElement child, Action action)
    {
        var button = Button("", action);
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.Content = child;
        button.Background = Brushes.Transparent;
        button.BorderThickness = new Thickness(0);
        button.Padding = new Thickness(0);
        return button;
    }
    // Выбор лаунчера внутри кнопки «Играть»: полоска с названием открывает меню со всеми действиями.
    // The games the launcher can start: pick one with a click; the icons on the right manage it.
    UIElement GamePanel()
    {
        var head = new DockPanel {Margin = new Thickness(0, 0, 0, 8)};
        var add = Button(T("+ Add launcher"), LauncherDialog); add.Padding = new Thickness(12, 6, 12, 6);
        DockPanel.SetDock(add, Dock.Right); head.Children.Add(add);
        var title = Text(T("Game launcher"), 15, "#F5E8F5", true); title.VerticalAlignment = VerticalAlignment.Center; head.Children.Add(title);

        var rows = new StackPanel();
        foreach (var entry in store.Data.Launchers) {
            var active = entry.Id == store.Data.Selected;
            var picture = new Border {Width = 40, Height = 40, CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 12, 0), Background = Sunset(), Child = Glyph("\uE7FC", 19, Brushes.White)};
            try {
                if (entry.Logo != "") {
                    var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.UriSource = new Uri(Path.Combine(store.Folder, entry.Logo)); image.EndInit();
                    picture.Background = new ImageBrush(image) {Stretch = Stretch.UniformToFill}; picture.Child = null;
                }
            }
            catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException) { } // a broken picture keeps the default one

            var name = Cell(entry.Name, 14, MpText, true);
            var path = Cell(entry.Path, 11, MpMuted); path.ToolTip = entry.Path;
            var words = Vertical(name, path); words.VerticalAlignment = VerticalAlignment.Center;
            var inside = new DockPanel();
            DockPanel.SetDock(picture, Dock.Left); inside.Children.Add(picture);
            var mark = Glyph(active ? "\uE73E" : "", 15, C(MpPink)); mark.Width = 22; mark.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(mark, Dock.Right); inside.Children.Add(mark);
            inside.Children.Add(words);

            var choose = Button("", () => {store.Data.Selected = entry.Id; store.Save(); Render();});
            choose.Content = inside; choose.HorizontalAlignment = HorizontalAlignment.Stretch; choose.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            choose.Padding = new Thickness(10, 8, 10, 8); choose.Background = C(active ? "#3F1E4C" : "#00000000"); choose.BorderBrush = C(active ? MpPink : MpBorder);
            System.Windows.Automation.AutomationProperties.SetName(choose, entry.Name);

            var row = new DockPanel {Margin = new Thickness(0, 0, 0, 8)};
            void Tool(string glyph, string hint, Action action) {
                var button = Button("", action); button.Content = Glyph(glyph, 14, C(MpText)); button.ToolTip = hint;
                button.Width = 36; button.Height = 36; button.Padding = new Thickness(0); button.Margin = new Thickness(6, 0, 0, 0); button.BorderBrush = C(MpBorder);
                System.Windows.Automation.AutomationProperties.SetName(button, hint);
                DockPanel.SetDock(button, Dock.Right); row.Children.Add(button);
            }
            Tool("\uE74D", T("Remove from list"), () => {
                store.Data.Launchers.Remove(entry);
                if (store.Data.Selected == entry.Id) store.Data.Selected = store.Data.Launchers.FirstOrDefault()?.Id ?? "";
                store.Save(); Render();
            });
            Tool("\uE838", T("Open launcher folder"), () => OpenFolder(Path.GetDirectoryName(entry.Path)!));
            Tool("\uE70F", T("Choose game folder…"), () => {
                var dialog = new OpenFolderDialog {Title = T("Folder with larp.exe")};
                if (dialog.ShowDialog(this) != true) return;
                if (!File.Exists(Path.Combine(dialog.FolderName, "larp.exe"))) throw new InvalidDataException("larp.exe was not found.");
                entry.GameDirectory = dialog.FolderName; store.Save(); Render();
            });
            row.Children.Add(choose);
            rows.Children.Add(row);
        }
        if (rows.Children.Count == 0) {
            var empty = Text(T("No launcher yet. Add the file that starts your game."), 12, MpMuted); empty.Margin = new Thickness(0, 6, 0, 6);
            rows.Children.Add(empty);
        }
        var list = new ScrollViewer {Content = rows, MaxHeight = 132, VerticalScrollBarVisibility = ScrollBarVisibility.Auto};
        return Vertical(head, list);
    }

    void LauncherDialog()
    {
        Dialog(T("Add launcher"), (body, dialog, save) => {
            var name = Field(body, T("Name")); var file = Field(body, T("Launch file")); file.IsReadOnly = true;
            var pick = Button(T("Choose EXE / BAT / CMD / PS1"), () => {var path = Pick("Windows launcher|*.exe;*.bat;*.cmd;*.ps1", T("Launch file")); if (path == null) return; Validation.Launcher(path); file.Text = path; if (name.Text == "") name.Text = Path.GetFileNameWithoutExtension(path);}); body.Children.Add(pick);
            var logo = ""; var logoButton = Button(T("Logo · optional"), () => {logo = Pick("Image|*.png;*.jpg;*.jpeg;*.webp;*.ico", "Logo") ?? "";}); logoButton.Margin = new Thickness(0, 10, 0, 0); body.Children.Add(logoButton);
            body.Children.Add(Note(T("File format and launch commands are checked. Scripts can run arbitrary commands. A changed file requires confirmation.")));
            save.Click += (_, _) => Run(() => {var check = Validation.Launcher(file.Text); var entry = new LauncherEntry {Name = Validation.Name(name.Text), Path = file.Text, Sha256 = check.Sha256, Logo = launch.CopyLogo(logo)}; store.Data.Launchers.Add(entry); store.Data.Selected = entry.Id; store.Save(); dialog.Close(); Render();});
        }, T("Add"));
    }
    UIElement Empty(string title, string description, string action, Action click)
    {
        var panel = Vertical(Text(title, 19, "#E7D2EC", true), Note(description), Button(action, click)); panel.HorizontalAlignment = HorizontalAlignment.Center; panel.MaxWidth = 430; panel.Margin = new Thickness(20, 24, 20, 24); return panel;
    }
    void ModDialog()
    {
        var file = Pick("Mod|*.dll", T("Add a mod")); if (file == null) return;
        var check = Validation.Mod(file);
        Dialog(T("New mod"), (body, dialog, save) => {
            var name = Field(body, T("Name"), Path.GetFileNameWithoutExtension(file)); var description = Field(body, T("Description"), multiline: true);
            body.Children.Add(Note(check.Api == "unknown" ? T("The DLL will be saved in your library. It needs a compatible LeoniX API to run.") : T("Compatible mod: ") + check.Api));
            save.Click += (_, _) => Run(() => {var mod = launch.AddMod(file, name.Text, description.Text, ""); if (mod.Api != "unknown") launch.Toggle(mod); mod.Sources = [file]; store.Save(); dialog.Close(); Render();});
        }, T("Add"));
    }
    void EditModDialog(ModEntry mod)
    {
        var current = mod.Sources.FirstOrDefault(File.Exists) ?? store.ModFile(mod);
        Dialog(T("Mod settings"), (body, dialog, save) => {
            var name = Field(body, T("Name"), string.IsNullOrWhiteSpace(mod.Description) ? mod.Name : mod.Description);
            var file = Field(body, T("DLL path"), current);
            body.Children.Add(Button(T("Choose file"), () => {file.Text = Pick("Windows x64 DLL|*.dll", T("Choose DLL")) ?? file.Text;}));
            save.Click += (_, _) => Run(() => {
                var title = Validation.Name(name.Text);
                var path = Path.GetFullPath(file.Text.Trim().Trim('"'));
                if (!string.Equals(path, current, StringComparison.OrdinalIgnoreCase)) {
                    if (Validation.Mod(path).Api != mod.Api) throw new InvalidDataException(T("This DLL does not fit: a mod with the same API is required (") + mod.Api + ").");
                    mod.Sources = [path];
                    // Старая дата у копии в библиотеке: автозамена сразу возьмёт новый файл и заменит его в игре.
                    var library = store.ModFile(mod);
                    if (File.Exists(library)) File.SetLastWriteTimeUtc(library, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                }
                mod.Description = title;
                store.Save(); dialog.Close(); Render();
            });
        });
    }
    Button SquareCheck(bool on, Action click)
    {
        var box = new Border {Width = 27, Height = 27, CornerRadius = new CornerRadius(6), Background = on ? C(Theme.Light ? MpPink : "#FAF8FC") : C("#3FFFFFFF"), BorderBrush = C("#B4AAAEB9"), BorderThickness = new Thickness(1)};
        if (on) box.Child = new System.Windows.Shapes.Path {Data = Geometry.Parse("M 0,10 L 7,17 L 22,0"), Stroke = C("#555762"), StrokeThickness = 4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Width = 17, Height = 14, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center};
        var toggle = ReferenceButton(box, click);
        toggle.Width = 27;
        toggle.Height = 27;
        toggle.VerticalAlignment = VerticalAlignment.Center;
        toggle.HorizontalAlignment = HorizontalAlignment.Center;
        return toggle;
    }
    UIElement ModsPage()
    {
        var root = new Grid();
        var rows = new StackPanel {Margin = new Thickness(26, 26, 26, 26)};
        statusRows.Clear();
        AddMapRows(rows);
        var head = new DockPanel {Margin = new Thickness(0, 10, 0, 12)};
        var add = Button(T("+ Add mod"), ModDialog);
        DockPanel.SetDock(add, Dock.Right); head.Children.Add(add);
        var caption = Text(T("Mods"), 17, "#F5E8F5", true); caption.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(caption);
        rows.Children.Add(head);
        foreach (var mod in store.Data.Mods) {
            var row = new Grid {MinHeight = 68, Background = C("#4F9B91AC"), Margin = new Thickness(0, 0, 0, 14)};
            row.SizeChanged += (_, e) => row.Clip = new RectangleGeometry(new Rect(e.NewSize), 12, 12);
            row.ColumnDefinitions.Add(new ColumnDefinition());
            foreach (var width in new[] {28, 44, 44, 48, 54}) row.ColumnDefinitions.Add(new ColumnDefinition {Width = new GridLength(width)});
            // Сверху — название, которое дал пользователь (описание), снизу — полный путь к DLL мода.
            var name = Text(string.IsNullOrWhiteSpace(mod.Description) ? mod.Name : mod.Description, 16, "#FFFFFF");
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var path = Text(mod.Sources.FirstOrDefault(File.Exists) ?? store.ModFile(mod), 11, "#CDC5D5");
            path.TextWrapping = TextWrapping.Wrap;
            path.Margin = new Thickness(2, 5, 0, 0);
            var copy = Vertical(name, path);
            copy.Margin = new Thickness(16, 9, 16, 10);
            copy.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(copy, 0);
            row.Children.Add(copy);
            AddStatus(row, copy, () => ModStatus(mod), () => ReloadMod(mod), () => UnloadMod(mod));
            var toggle = SquareCheck(mod.Enabled, () => {launch.Toggle(mod); Render();});
            toggle.ToolTip = mod.Enabled ? T("Disable mod") : T("Enable mod");
            Grid.SetColumn(toggle, 5);
            row.Children.Add(toggle);
            var gear = ReferenceButton(new TextBlock {Text = "\uE713", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 22, Foreground = C("#FAF8FC")}, () => EditModDialog(mod));
            gear.Width = 36;
            gear.Height = 36;
            gear.VerticalAlignment = VerticalAlignment.Center;
            gear.ToolTip = T("Edit name and DLL path");
            System.Windows.Automation.AutomationProperties.SetName(gear, "edit-mod");
            Grid.SetColumn(gear, 4);
            row.Children.Add(gear);
            var context = new ContextMenu();
            var remove = new MenuItem {Header = T("Remove from library")};
            remove.Click += (_, _) => Run(() => {store.Data.Mods.Remove(mod); store.Save(); Render();});
            context.Items.Add(remove);
            row.ContextMenu = context;
            rows.Children.Add(row);
        }
        if (store.Data.Mods.Count == 0) {
            var note = Text(T("Installed mods will appear here"), 17, "#C2B7D0");
            note.Margin = new Thickness(0, 18, 0, 0);
            rows.Children.Add(note);
        }
        root.Children.Add(new ScrollViewer {Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto});
        return root;
    }
    static void Link(string url) => Process.Start(new ProcessStartInfo(url) {UseShellExecute = true});
    static void OpenFolder(string folder) => Process.Start(new ProcessStartInfo("explorer.exe") {ArgumentList = {folder}, UseShellExecute = false});
}

// ----- App.xaml -----
// ----- Theme -----
// The launcher is drawn in dark colors; the light theme translates each of them.
public static class Theme
{
    public static bool Light;

    static readonly Dictionary<string, string> Exact = new(StringComparer.OrdinalIgnoreCase) {
        // page, cards, raised buttons, borders, inputs, grid lines
        ["#0C0D18"] = "#FFF7F8", ["#D616182C"] = "#DEFFFFFF", ["#212440"] = "#FCEFF5", ["#2C3050"] = "#F0DCE8", ["#0B0C17"] = "#FBF6FA", ["#20233C"] = "#F5E8F0",
        // text, muted, dim
        ["#ECEDF6"] = "#2C1B38", ["#9296B8"] = "#7A6687", ["#62668A"] = "#A793AE",
        // selection, header, pill, hero cards
        ["#35305F"] = "#FFE4EF", ["#3F1E4C"] = "#FFE1EE", ["#14101F"] = "#FFFFFF", ["#0C0915"] = "#FFFFFF", ["#15102A"] = "#FFF1F6", ["#33275A"] = "#F6D3E3",
        ["#3A1840"] = "#FFDCEC", ["#5A2A55"] = "#F7B9D6", ["#4A2A55"] = "#F4CBDF", ["#322C50"] = "#F0DCE8",
        // accents
        ["#C51D172A"] = "#FCEFF5", ["#50493B58"] = "#F0DCE8", ["#21172B"] = "#FBF6FA", ["#100C17"] = "#FBF6FA", ["#3E3049"] = "#EBD8E4", ["#493052"] = "#EBD8E4",
        ["#FF3E8C"] = "#F2317F", ["#34D399"] = "#10A875", ["#FBBF24"] = "#C07F12", ["#F87171"] = "#E0393E", ["#FF8DB8"] = "#DE3A78", ["#2D172C"] = "#2D172C",
        // translucent cards and rows, shade over the background
        ["#D9141124"] = "#F2FFFFFF", ["#BA15111F"] = "#EDFFFFFF", ["#4F9B91AC"] = "#F0FFFFFF", ["#8C0D091A"] = "#1AFFFFFF", ["#6B0D091A"] = "#1AFFFFFF",
    };

    public static Color Map(string value)
    {
        var color = (Color)ColorConverter.ConvertFromString(value);
        if (!Light || color.A == 0) return color;
        if (Exact.TryGetValue(value, out var exact)) return (Color)ColorConverter.ConvertFromString(exact);
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), light = (max + min) / 2, delta = max - min;
        var saturation = delta == 0 ? 0 : delta / (1 - Math.Abs(2 * light - 1));
        var hue = delta == 0 ? 0 : max == r ? ((g - b) / delta + 6) % 6 : max == g ? (b - r) / delta + 2 : (r - g) / delta + 4;
        if (saturation > .75 && light is > .45 and < .72) return color; // bright accents stay as they are
        // dark surfaces become light ones, light text becomes dark
        double target = light < .2 ? 1 - light * .55 : light < .42 ? 1 - light * .5 : light > .62 ? Math.Max(.12, (1 - light) * 1.1) : light * .85;
        var strength = Math.Min(saturation, .5);
        var chroma = (1 - Math.Abs(2 * target - 1)) * strength;
        var second = chroma * (1 - Math.Abs(hue % 2 - 1));
        var (x, y, z) = (int)hue switch {0 => (chroma, second, 0.0), 1 => (second, chroma, 0.0), 2 => (0.0, chroma, second), 3 => (0.0, second, chroma), 4 => (second, 0.0, chroma), _ => (chroma, 0.0, second)};
        var floor = target - chroma / 2;
        return Color.FromArgb(color.A, (byte)Math.Round((x + floor) * 255), (byte)Math.Round((y + floor) * 255), (byte)Math.Round((z + floor) * 255));
    }

    // The colors used by the XAML styles.
    public static void Apply()
    {
        var resources = Application.Current.Resources;
        foreach (var key in new[] {"0C0915", "0D0A14", "100C17", "15102A", "21172B", "211929", "21192B", "241A2E", "292231", "2D172C", "33275A", "34D399", "3D293E", "3E3049", "473047", "493047", "493052", "494051", "50493B58", "514056", "62405D", "68526F", "6B0D091A", "71667E", "795063", "796080", "80445F", "A99FC4", "B78FAF", "C51D172A", "C683A7", "C6B6D0", "C7B3D1", "CDC3D5", "DAA5C1", "E3CCE8", "E6D2ED", "E7DBEF", "ECEDF6", "EEE5F5", "F02B1D35", "F2E9F5", "F4DCEB", "F4EEF6", "F5B4C6", "FF8DB8", "FFA6CE", "FFBFDA", "FFE2F1", "FFE9F4", "FFF4F9"}) resources["c" + key] = new SolidColorBrush(Map("#" + key));
        foreach (var (name, key) in new[] {("Ink", "F4EEF6"), ("Muted", "95869F"), ("Panel", "191421"), ("Line", "292130")}) resources[name] = new SolidColorBrush(Map("#" + key));
    }
}

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Messages from Windows and .NET are shown in English too.
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = new System.Globalization.CultureInfo("en-US");
        System.Threading.Thread.CurrentThread.CurrentUICulture = System.Globalization.CultureInfo.DefaultThreadCurrentUICulture;
        DispatcherUnhandledException += (_, args) => {
            MessageBox.Show(args.Exception.Message, "LeoniX", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
    }
}

// ----- MainWindow.Navigation -----
public partial class MainWindow
{
    void GoToPage(int index)
    {
        if (page == index) return;
        page = index; tab = 0;
        if (index == 2) {internetTab = true; selectFirst = true;} // multiplayer always opens on "Internet" with the first server
        Render();
        if (index == 2) _ = RunAsync(() => RefreshList()); // a fresh list on every visit
    }

    static StackPanel TabContent(string glyph, string label)
    {
        var content = new StackPanel {Orientation = Orientation.Horizontal};
        content.Children.Add(new TextBlock {Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center});
        content.Children.Add(new TextBlock {Text = label, FontSize = 16, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center});
        return content;
    }

    // The pages of the launcher: the same row of tabs at the top of each of them.
    UIElement TopTabs()
    {
        var row = new StackPanel {Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left};
        var host = localServer.Running ? T("My server") : T("Create server");
        foreach (var (index, glyph, label) in new[] {(2, "\uE716", T("Multiplayer")), (3, "\uE7B8", T("Mods")), (HostPageIndex, "\uE968", host), (4, "\uE713", T("Settings")), (5, "\uE946", T("About"))}) {
            var active = page == index;
            var button = Button("", () => GoToPage(index));
            button.Content = TabContent(glyph, label);
            button.Background = C(active ? "#3F1E4C" : "#00000000"); button.BorderBrush = C(active ? MpPink : "#00000000"); button.Foreground = C(active ? MpText : MpMuted);
            button.Padding = new Thickness(13, 9, 13, 9); button.Margin = new Thickness(0, 0, 4, 0);
            if (active && Theme.Light) {button.Background = Sunset(); button.BorderBrush = Brushes.Transparent; button.Foreground = Brushes.White;}
            if (index == HostPageIndex && localServer.Running) {if (!(active && Theme.Light)) button.Foreground = C(MpText); if (!active) button.BorderBrush = C(MpGreen);}
            System.Windows.Automation.AutomationProperties.SetName(button, label);
            row.Children.Add(button);
        }
        return row;
    }
}

// ----- MainWindow.Host -----
// The "Create server" page: the form and a live preview, or the dashboard of the running server.
public partial class MainWindow
{
    const int HostPageIndex = 6;
    string? hostName;
    string hostPort = "27015", hostPassword = "";
    int hostSlots = 50;
    bool hostBots = true, hostStarting;

    bool ShowsServer => page == 2 || (page == HostPageIndex && localServer.Running);

    UIElement HostPage()
    {
        if (localServer.Running) return HostDashboard();
        var root = new StackPanel {MaxWidth = 980};
        root.Children.Add(HostHero());
        var columns = new Grid {Margin = new Thickness(0, 14, 0, 0)};
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.ColumnDefinitions.Add(new ColumnDefinition {Width = new GridLength(14)});
        columns.ColumnDefinitions.Add(new ColumnDefinition {Width = new GridLength(310)});
        var (form, preview) = HostForm(); Place(columns, form, 0); Place(columns, preview, 2);
        root.Children.Add(columns);
        return root;
    }

    static Border HostCard(UIElement child, double padding = 20) => new() {Child = child, Padding = new Thickness(padding), Background = C(MpCard), BorderBrush = C(MpBorder), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14)};
    static TextBlock Glyph(string glyph, double size, Brush color) => new() {Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = size, Foreground = color, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center};

    UIElement HostHero()
    {
        var running = localServer.Running;
        var icon = new Border {Width = 56, Height = 56, CornerRadius = new CornerRadius(16), Background = Sunset(), Child = Glyph("", 26, Brushes.White), Margin = new Thickness(0, 0, 16, 0)};
        var title = Text(running ? T("Your server is online") : T("Create your own server"), 22, MpText, true);
        var about = Text(running ? T("It keeps running while the launcher is open.") : T("Set it up, press Start and invite your friends. It runs on this computer."), 12, MpMuted);
        about.Margin = new Thickness(0, 3, 0, 0);
        var words = Vertical(title, about); words.VerticalAlignment = VerticalAlignment.Center;
        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left); row.Children.Add(icon);
        var badge = HostBadge(running ? T("ONLINE") : T("OFFLINE"), running ? MpGreen : MpDim);
        if (running) {
            var stop = MpButton(T("Stop server"), StopServer, "\uE71A");
            stop.BorderBrush = C(MpRed); stop.Foreground = C(MpRed); stop.Background = C("#14101F"); stop.Margin = new Thickness(8, 0, 0, 0); stop.VerticalAlignment = VerticalAlignment.Center;
            System.Windows.Automation.AutomationProperties.SetName(stop, "server-stop");
            DockPanel.SetDock(stop, Dock.Right); row.Children.Add(stop);
            var open = MpButton(T("Server list"), ShowOwnServer, "\uE716");
            open.Background = Sunset(); open.BorderThickness = new Thickness(0); open.Foreground = Brushes.White; open.FontWeight = FontWeights.Bold; open.Margin = new Thickness(8, 0, 0, 0); open.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(open, Dock.Right); row.Children.Add(open);
        }
        DockPanel.SetDock(badge, Dock.Right); row.Children.Add(badge);
        row.Children.Add(words);
        var card = HostCard(row);
        card.Background = new LinearGradientBrush(Theme.Map("#3A1840"), Theme.Map(MpCard), 0);
        card.BorderBrush = C(running ? MpGreen : "#5A2A55");
        return card;
    }

    static Border HostBadge(string label, string color)
    {
        var row = new StackPanel {Orientation = Orientation.Horizontal};
        row.Children.Add(new System.Windows.Shapes.Ellipse {Width = 8, Height = 8, Fill = C(color), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center});
        row.Children.Add(new TextBlock {Text = label, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = C(color)});
        return new Border {Child = row, Background = C("#14101F"), BorderBrush = C(MpBorder), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 5, 13, 5), VerticalAlignment = VerticalAlignment.Center};
    }

    (UIElement Form, UIElement Preview) HostForm()
    {
        hostName ??= "";
        var title = Text("", 17, MpText, true); title.TextTrimming = TextTrimming.CharacterEllipsis; title.TextWrapping = TextWrapping.NoWrap;
        var facts = new StackPanel();
        void Preview()
        {
            title.Text = hostName!.Trim() == "" ? T("Unnamed server") : hostName.Trim();
            facts.Children.Clear();
            foreach (var (glyph, key, value) in new[] {
                ("", T("Player slots"), hostSlots.ToString()),
                ("", T("Bots"), hostBots ? LocalServer.BotCount.ToString() : T("off")),
                ("", T("Password"), hostPassword == "" ? T("open to everyone") : hostPassword.Length == 6 ? T("protected") : T("needs 6 digits")),
                ("", T("Port (UDP)"), hostPort),
                ("", T("Mode"), "freeroam")}) {
                var line = new DockPanel {Margin = new Thickness(0, 9, 0, 0)};
                var sign = Glyph(glyph, 13, C(MpPink)); sign.Margin = new Thickness(0, 0, 9, 0);
                DockPanel.SetDock(sign, Dock.Left); line.Children.Add(sign);
                var shown = Text(value, 12, MpText, true); DockPanel.SetDock(shown, Dock.Right); line.Children.Add(shown);
                line.Children.Add(Text(key, 12, MpMuted));
                facts.Children.Add(line);
            }
        }

        TextBlock Caption(string value) {var text = Text(value.ToUpperInvariant(), 10, MpMuted, true); text.Margin = new Thickness(0, 14, 0, 7); return text;}
        TextBox Input(StackPanel into, string hint, string value, int max, bool digits, Action<string> changed)
        {
            var (frame, box) = MpField(hint, value, max);
            frame.MinHeight = 40; box.FontSize = 14;
            box.GotKeyboardFocus += (_, _) => frame.BorderBrush = C(MpPink);
            box.LostKeyboardFocus += (_, _) => frame.BorderBrush = C(MpBorder);
            if (digits) box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsAsciiDigit);
            box.TextChanged += (_, _) => {changed(box.Text); Preview();};
            System.Windows.Automation.AutomationProperties.SetName(box, hint);
            into.Children.Add(frame); return box;
        }

        var form = new StackPanel();
        var name = Caption(T("Server name")); name.Margin = new Thickness(0, 0, 0, 7); form.Children.Add(name);
        Input(form, T("Come up with a name for your server"), hostName, 48, false, value => hostName = value);

        form.Children.Add(Caption(T("Player slots")));
        var slots = new DockPanel();
        var count = Text(hostSlots.ToString(), 20, MpText, true); count.Width = 54; count.TextAlignment = TextAlignment.Center; count.VerticalAlignment = VerticalAlignment.Center;
        var chips = new List<(int Value, Button Button)>();
        void Slots(int value)
        {
            hostSlots = Math.Clamp(value, 2, 50); count.Text = hostSlots.ToString();
            foreach (var (preset, chip) in chips) {chip.Background = C(preset == hostSlots ? "#3F1E4C" : MpInput); chip.BorderBrush = C(preset == hostSlots ? MpPink : MpBorder);}
            Preview();
        }
        Button Small(string label, Action action, double width)
        {
            var button = Button(label, action); button.Width = width; button.Height = 38; button.Padding = new Thickness(0);
            button.Background = C(MpInput); button.BorderBrush = C(MpBorder); button.Foreground = C(MpText); button.FontSize = 14;
            return button;
        }
        var stepper = new StackPanel {Orientation = Orientation.Horizontal};
        stepper.Children.Add(Small("−", () => Slots(hostSlots - 1), 38)); stepper.Children.Add(count); stepper.Children.Add(Small("+", () => Slots(hostSlots + 1), 38));
        DockPanel.SetDock(stepper, Dock.Left); slots.Children.Add(stepper);
        var presets = new StackPanel {Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right};
        foreach (var preset in new[] {10, 20, 32, 50}) {
            var chip = Small(preset.ToString(), () => Slots(preset), 46); chip.Margin = new Thickness(6, 0, 0, 0);
            chips.Add((preset, chip)); presets.Children.Add(chip);
        }
        slots.Children.Add(presets);
        form.Children.Add(slots);

        var pair = new Grid();
        pair.ColumnDefinitions.Add(new ColumnDefinition()); pair.ColumnDefinitions.Add(new ColumnDefinition {Width = new GridLength(12)}); pair.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel(); left.Children.Add(Caption(T("Port (UDP)"))); Input(left, T("Port (UDP)"), hostPort, 5, true, value => hostPort = value);
        var right = new StackPanel(); right.Children.Add(Caption(T("Password (optional)"))); Input(right, T("6 digits"), hostPassword, 6, true, value => hostPassword = value);
        Place(pair, left, 0); Place(pair, right, 2); form.Children.Add(pair);

        var bots = new CheckBox {Content = T($"Add {LocalServer.BotCount} bots so the server is not empty"), IsChecked = hostBots, Foreground = C(MpText), FontSize = 13, Margin = new Thickness(0, 18, 0, 0)};
        bots.Click += (_, _) => {hostBots = bots.IsChecked == true; Preview();};
        form.Children.Add(bots);

        var start = Button("", () => _ = RunAsync(StartHost), true);
        var label = new StackPanel {Orientation = Orientation.Horizontal};
        var play = Glyph("", 15, Brushes.White); play.Margin = new Thickness(0, 0, 10, 0); label.Children.Add(play);
        label.Children.Add(new TextBlock {Text = hostStarting ? T("Starting…") : T("Start server"), FontSize = 16, FontWeight = FontWeights.Bold, Foreground = Brushes.White});
        start.Content = label; start.Background = Sunset(); start.BorderThickness = new Thickness(0); start.IsEnabled = !hostStarting;
        start.HorizontalAlignment = HorizontalAlignment.Stretch; start.Padding = new Thickness(0, 13, 0, 13); start.Margin = new Thickness(0, 14, 0, 0);
        System.Windows.Automation.AutomationProperties.SetName(start, "server-start");

        var caption = Text(T("PREVIEW"), 10, MpMuted, true); caption.Margin = new Thickness(0, 0, 0, 10);
        var preview = Vertical(caption, title, facts);
        var tip = Text(T("Friends on your network connect right away. For friends over the internet, forward this UDP port on your router. A listed server shows your public IP."), 11, MpMuted);
        tip.LineHeight = 17; tip.Margin = new Thickness(0, 12, 0, 0);
        var side = new DockPanel {LastChildFill = false};
        var card = HostCard(preview); DockPanel.SetDock(card, Dock.Top); side.Children.Add(card);
        DockPanel.SetDock(start, Dock.Top); side.Children.Add(start);
        DockPanel.SetDock(tip, Dock.Top); side.Children.Add(tip);
        Slots(hostSlots);
        return (HostCard(form), side);
    }

    // The running server: addresses on top, players with their ping and the chat below.
    UIElement HostDashboard()
    {
        StartServerTimers();
        var own = "127.0.0.1:" + localServer.Port;
        var root = new Grid {MaxWidth = 1400};
        foreach (var height in new[] {GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto})
            root.RowDefinitions.Add(new RowDefinition {Height = height});
        Place(root, HostHero(), row: 0);

        var addresses = new System.Windows.Controls.Primitives.UniformGrid {Rows = 1, Margin = new Thickness(-5, 10, -5, 10)};
        void Address(string key, string value, bool copy)
        {
            var row = new DockPanel();
            if (copy) {
                var button = MpButton("", () => {Clipboard.SetText(value); Toast(T("Copied."));}, "\uE8C8");
                button.ToolTip = T("Copy"); button.VerticalAlignment = VerticalAlignment.Center;
                System.Windows.Automation.AutomationProperties.SetName(button, T("Copy") + " " + key);
                DockPanel.SetDock(button, Dock.Right); row.Children.Add(button);
            }
            var shown = Cell(value, copy ? 16 : 13, copy ? MpText : MpMuted, true); shown.Margin = new Thickness(0, 4, 0, 0); shown.ToolTip = value;
            row.Children.Add(Vertical(Cell(key, 10, MpMuted, true), shown));
            var tile = HostCard(row, 12); tile.Margin = new Thickness(5, 0, 5, 0); addresses.Children.Add(tile);
        }
        Address(T("SAME NETWORK (LAN)"), $"{LocalServer.LanAddress()}:{localServer.Port}", true);
        var listed = localServer.PublicAddress != "";
        Address(T("OVER THE INTERNET"), listed ? localServer.PublicAddress : T("waiting for the server list…"), listed);
        Address(T("PASSWORD"), localServer.Password != "" ? localServer.Password : T("no password"), localServer.Password != "");
        Place(root, addresses, row: 1);

        var lists = new Grid();
        lists.ColumnDefinitions.Add(new ColumnDefinition {Width = new GridLength(330)});
        lists.ColumnDefinitions.Add(new ColumnDefinition {Width = new GridLength(10)});
        lists.ColumnDefinitions.Add(new ColumnDefinition());
        Place(lists, PlayersCard(), 0); Place(lists, ChatCard(), 2);
        Place(root, lists, row: 2);

        var note = Text(T("Friends over the internet need this UDP port forwarded on your router. The server runs while the launcher is open."), 11, MpMuted);
        note.Margin = new Thickness(2, 8, 0, 0);
        Place(root, note, row: 3);

        multiplayerRoot = root; // same height as the window, like the server list
        Dispatcher.BeginInvoke(() => {
            FitMultiplayer();
            if (page == HostPageIndex && localServer.Running) _ = RunAsync(async () => {await SelectServer(own); FillSelected(); RenderChat();});
        });
        return root;
    }

    void ShowOwnServer()
    {
        var own = "127.0.0.1:" + localServer.Port;
        page = 2; tab = 0; internetTab = false; selectFirst = false;
        Render();
        _ = RunAsync(async () => {await SelectServer(own); await RefreshServers();});
    }

    // Is a server of this name answering in the public list right now? Capitals and extra spaces do not count.
    async Task<bool> NameTaken(string name)
    {
        static string Plain(string value) => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var wanted = Plain(name);
        if (wanted == "") return false;
        var list = new List<string> {ServerDirectory.Address};
        try {list.AddRange(await ServerDirectory.Load());}
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException) {Log(T("The public server list is unavailable: ") + error.Message);}
        var found = await Task.WhenAll(list.Distinct().Select(NativeNetwork.Query));
        return found.Any(x => x.Online && string.Equals(Plain(x.Name), wanted, StringComparison.OrdinalIgnoreCase));
    }

    async Task StartHost()
    {
        if (hostStarting || localServer.Running) return;
        if (!int.TryParse(hostPort.Trim(), out var number)) throw new InvalidDataException(T("The port must be a number."));
        if ((hostName ?? "").Trim().Length < 3) throw new InvalidDataException(T("Come up with your own server name, at least 3 characters."));
        hostStarting = true; Render();
        try {
            if (await NameTaken(hostName!))
                throw new InvalidOperationException(T($"A server named \"{hostName!.Trim()}\" is already in the list. Choose another name."));
            await localServer.Start(hostName!, number, hostSlots, hostPassword.Trim(), store.Folder, hostBots);
        }
        finally {hostStarting = false; Render();}
        var address = "127.0.0.1:" + number;
        store.Data.Servers.Remove(address); store.Data.Servers.Insert(0, address); store.Save();
        servers.RemoveAll(x => x.Address == address);
        var lan = LocalServer.LanAddress();
        Log(T($"Server started. Address for friends: {lan}:{number}"));
        Toast(T($"Server started. Address for friends: {lan}:{number}"));
        // The master server answers a few seconds later: show the public address when it does.
        for (var i = 0; i < 40 && localServer.Running && localServer.PublicAddress == ""; i++) await Task.Delay(500);
        if (page == HostPageIndex) Render();
    }

    void StopServer()
    {
        var address = "127.0.0.1:" + localServer.Port;
        localServer.Stop(); servers.RemoveAll(x => x.Address == address); serverDetails.Remove(address);
        if (selectedServer == address) {
            selectedServer = ""; messages.Clear();
            if (lobbyActive) {NativeNetwork.lx_lobby_stop(); lobbyActive = false; chatTimer.Stop();}
        }
        Log(T("Your server was stopped."));
        Render(); _ = RunAsync(RefreshServers);
    }
}

// ----- MainWindow.Dialogs -----
public partial class MainWindow
{
    bool Confirm(string title, string text)
    {
        var result = false;
        Dialog(title, (body, window, accept) => {
            var message = Text(text, 12, "#D8CBDF");
            message.LineHeight = 21;
            body.Children.Add(message);
            accept.Click += (_, _) => {result = true; window.Close();};
        }, T("Continue"));
        return result;
    }
}

// ----- MainWindow.WindowChrome -----
public partial class MainWindow
{
    void InitializeWindowBounds()
    {
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessage);
        StateChanged += (_, _) => {
            WindowFrame.BorderThickness = new Thickness(WindowState == WindowState.Maximized ? 0 : 1);
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };
    }
    static IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Respect the current monitor's work area when using a custom title bar.
        if (message != 0x0024) return IntPtr.Zero;
        var monitor = MonitorFromWindow(hwnd, 2);
        var info = new MonitorInfo {Size = Marshal.SizeOf<MonitorInfo>()};
        if (!GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;
        var bounds = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        bounds.MaxPosition = new NativePoint(info.Work.Left - info.Monitor.Left, info.Work.Top - info.Monitor.Top);
        bounds.MaxSize = new NativePoint(info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
        Marshal.StructureToPtr(bounds, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }
    [StructLayout(LayoutKind.Sequential)] struct NativePoint(int x, int y) {public int X = x, Y = y;}
    [StructLayout(LayoutKind.Sequential)] struct NativeRect {public int Left, Top, Right, Bottom;}
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo {public int Size; public NativeRect Monitor, Work; public int Flags;}
    [StructLayout(LayoutKind.Sequential)] struct MinMaxInfo {public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;}
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}

// ----- MainWindow.Settings -----
// The language list and the launcher log.
public partial class MainWindow
{
    readonly TextBox LogBox = new() {IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 11, Padding = new Thickness(10), MinHeight = 120, VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto};

    UIElement SettingsPage()
    {
        StartServerTimers(); // also keeps the page as tall as the window
        TextBlock Heading(string value) {var text = Text(value, 15, "#F5E8F5", true); text.Margin = new Thickness(0, 0, 0, 12); return text;}

        // ----- language, theme, updates -----
        var languages = new ComboBox {Width = 200, HorizontalAlignment = HorizontalAlignment.Left, DisplayMemberPath = "Name", ItemsSource = Languages.All.Select(x => new {x.Code, x.Name}).ToList()};
        languages.SelectedIndex = Math.Max(0, Languages.All.ToList().FindIndex(x => x.Code == store.Data.Settings.Language));
        languages.SelectionChanged += (_, _) => Run(() => {
            var index = languages.SelectedIndex;
            if (index < 0) return;
            store.Data.Settings.Language = Languages.All[index].Code;
            store.Save();
            Render();
        });
        var themes = new StackPanel {Orientation = Orientation.Horizontal};
        foreach (var (code, glyph, label) in new[] {("dark", "", T("Dark")), ("light", "", T("Light"))}) {
            var active = Theme.Light == (code == "light");
            var choice = Button("", () => {
                store.Data.Settings.Theme = code; store.Save();
                Theme.Light = code == "light"; Theme.Apply(); Render();
            });
            choice.Content = TabContent(glyph, label);
            choice.Background = C(active ? "#3F1E4C" : "#00000000"); choice.BorderBrush = C(active ? MpPink : MpBorder); choice.Foreground = C(active ? MpText : MpMuted);
            choice.Padding = new Thickness(14, 8, 14, 8); choice.Margin = new Thickness(0, 0, 8, 0);
            System.Windows.Automation.AutomationProperties.SetName(choice, label);
            themes.Children.Add(choice);
        }
        var choices = Columns(-1, -1, -1);
        Place(choices, Vertical(Heading(T("Language")), languages), 0);
        Place(choices, Vertical(Heading(T("Theme")), themes), 1);
        Place(choices, Vertical(Heading(T("Updates")), UpdatePanel()), 2);

        // ----- logs -----
        if (LogBox.Parent is Panel old) old.Children.Remove(LogBox); // the box lives as long as the window
        ShowLog();
        var actions = new StackPanel {Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0)};
        void Action(string label, Action action) {var button = Button(label, action); button.Margin = new Thickness(0, 0, 8, 0); actions.Children.Add(button);}
        Action(T("Copy logs"), CopyLog);
        Action(T("Clear logs"), ClearLog);
        Action(T("Open folder"), () => OpenFolder(store.Folder));
        var logs = new DockPanel();
        var title = Heading(T("Logs")); DockPanel.SetDock(title, Dock.Top); logs.Children.Add(title);
        DockPanel.SetDock(actions, Dock.Bottom); logs.Children.Add(actions);
        logs.Children.Add(LogBox);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition {Height = GridLength.Auto});
        root.RowDefinitions.Add(new RowDefinition());
        var top = Surface(choices, 18); top.Margin = new Thickness(0, 0, 0, 14);
        Place(root, top, row: 0);
        var lower = Columns(330, 14, -1);
        Place(lower, Surface(VoicePanel(), 18), 0);
        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition {Height = GridLength.Auto});
        right.RowDefinitions.Add(new RowDefinition());
        var games = Surface(GamePanel(), 18); games.Margin = new Thickness(0, 0, 0, 14);
        Place(right, games, row: 0);
        Place(right, Surface(logs, 18), row: 1);
        Place(lower, right, 2);
        Place(root, lower, row: 1);
        multiplayerRoot = root;
        Dispatcher.BeginInvoke(FitMultiplayer);
        return root;
    }

    void CopyLog()
    {
        var file = Path.Combine(store.Folder, "launcher.log");
        var text = File.Exists(file) ? File.ReadAllText(file) : "";
        if (text == "") {Toast(T("The log is empty.")); return;}
        Clipboard.SetText(text); Toast(T("Logs copied."));
    }

    void ClearLog()
    {
        if (!Confirm(T("Clear logs"), T("Delete everything in the launcher log?"))) return;
        File.WriteAllText(Path.Combine(store.Folder, "launcher.log"), "");
        ShowLog(); Toast(T("Logs cleared."));
    }
}

// ----- MicMeter -----
// Live bars for the chosen microphone, so the player sees that it hears them. The microphone is open only
// while the bars are on the screen; nothing is recorded or sent anywhere.
sealed class MicMeter : FrameworkElement
{
    const int Bars = 40, Buffers = 4, Samples = 960; // 20 ms each at 48 kHz

    [StructLayout(LayoutKind.Sequential)]
    struct Format {public ushort Tag, Channels; public uint Rate, BytesPerSecond; public ushort Align, Bits, Extra;}
    [StructLayout(LayoutKind.Sequential)]
    struct Header {public IntPtr Data; public uint Length, Recorded; public IntPtr User; public uint Flags, Loops; public IntPtr Next, Reserved;}

    [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr input, uint device, ref Format format, IntPtr callback, IntPtr instance, int flags);
    [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr input, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr input, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr input, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveInStart(IntPtr input);
    [DllImport("winmm.dll")] static extern int waveInReset(IntPtr input);
    [DllImport("winmm.dll")] static extern int waveInClose(IntPtr input);

    readonly DispatcherTimer timer = new() {Interval = TimeSpan.FromMilliseconds(40)};
    readonly double[] levels = new double[Bars];
    readonly IntPtr[] headers = new IntPtr[Buffers];
    readonly Func<uint> device;
    readonly Func<int> gain;
    readonly Brush fill, idle;
    IntPtr input;
    bool failed;
    public double Loudest { get; private set; }

    public MicMeter(Func<uint> device, Func<int> gain, Brush fill, Brush idle)
    {
        this.device = device; this.gain = gain; this.fill = fill; this.idle = idle;
        Height = 34;
        timer.Tick += (_, _) => Listen();
        Loaded += (_, _) => timer.Start();
        Unloaded += (_, _) => {timer.Stop(); Close();};
    }

    // Another microphone was chosen: open it on the next tick.
    public void Restart() {Close(); failed = false;}

    void Open()
    {
        var format = new Format {Tag = 1, Channels = 1, Rate = 48000, BytesPerSecond = 96000, Align = 2, Bits = 16};
        if (waveInOpen(out input, device(), ref format, IntPtr.Zero, IntPtr.Zero, 0) != 0) {input = IntPtr.Zero; failed = true; return;}
        var size = Marshal.SizeOf<Header>();
        for (var i = 0; i < Buffers; i++) {
            headers[i] = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(new Header {Data = Marshal.AllocHGlobal(Samples * 2), Length = Samples * 2}, headers[i], false);
            waveInPrepareHeader(input, headers[i], size);
            waveInAddBuffer(input, headers[i], size);
        }
        waveInStart(input);
    }

    void Close()
    {
        if (input == IntPtr.Zero) return;
        waveInReset(input);
        var size = Marshal.SizeOf<Header>();
        for (var i = 0; i < Buffers; i++) {
            if (headers[i] == IntPtr.Zero) continue;
            var data = Marshal.PtrToStructure<Header>(headers[i]).Data;
            waveInUnprepareHeader(input, headers[i], size);
            Marshal.FreeHGlobal(data); Marshal.FreeHGlobal(headers[i]); headers[i] = IntPtr.Zero;
        }
        waveInClose(input); input = IntPtr.Zero;
    }

    void Listen()
    {
        if (Window.GetWindow(this) is {WindowState: WindowState.Minimized}) {Close(); return;}
        if (input == IntPtr.Zero && !failed) Open();
        var peak = 0;
        if (input != IntPtr.Zero) {
            var samples = new short[Samples];
            foreach (var pointer in headers) {
                var header = Marshal.PtrToStructure<Header>(pointer);
                if ((header.Flags & 1) == 0) continue; // not filled yet
                var count = (int)header.Recorded / 2;
                Marshal.Copy(header.Data, samples, 0, count);
                for (var i = 0; i < count; i++) peak = Math.Max(peak, Math.Abs((int)samples[i]));
                waveInAddBuffer(input, pointer, Marshal.SizeOf<Header>());
            }
        }
        // decibels, so quiet speech is visible too; the microphone level setting is applied as in the game
        var loudness = Math.Min(1.0, peak / 32768.0 * gain() / 100.0);
        var level = loudness <= 0 ? 0 : Math.Clamp((20 * Math.Log10(loudness) + 48) / 42, 0, 1);
        Array.Copy(levels, 1, levels, 0, Bars - 1);
        levels[^1] = level;
        Loudest = Math.Max(Loudest, level);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var step = ActualWidth / Bars;
        for (var i = 0; i < Bars; i++) {
            var height = Math.Max(3, levels[i] * ActualHeight);
            dc.DrawRoundedRectangle(levels[i] > .04 ? fill : idle, null, new Rect(i * step, (ActualHeight - height) / 2, Math.Max(1, step - 2), height), 1.5, 1.5);
        }
        if (failed) dc.DrawText(new FormattedText("Microphone unavailable", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, Brushes.IndianRed, 1), new Point(0, 8));
    }
}

// ----- MainWindow.Voice -----
// Voice chat settings. The mod re-reads voice.ini every two seconds, so changes work during the game.
public partial class MainWindow
{
    bool choosingKey;
    MicMeter? micMeter;

    [DllImport("winmm.dll")] static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern int waveInGetDevCapsW(nuint device, out WaveInCaps caps, int size);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WaveInCaps
    {
        public ushort Manufacturer, Product;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Formats;
        public ushort Channels, Reserved;
    }

    static List<string> Microphones()
    {
        var names = new List<string>();
        for (var i = 0u; i < waveInGetNumDevs(); i++)
            if (waveInGetDevCapsW(i, out var caps, Marshal.SizeOf<WaveInCaps>()) == 0) names.Add(caps.Name);
        return names;
    }

    UIElement VoicePanel()
    {
        var settings = store.Data.Settings;
        TextBlock Caption(string value) {var text = Text(value.ToUpperInvariant(), 10, MpMuted, true); text.Margin = new Thickness(0, 14, 0, 6); return text;}
        var heading = Text(T("Voice chat"), 15, "#F5E8F5", true);
        var enabled = new CheckBox {Content = T("Voice chat in the game"), IsChecked = settings.VoiceOn, Margin = new Thickness(0, 10, 0, 0)};
        enabled.Click += (_, _) => Run(() => {settings.VoiceOn = enabled.IsChecked == true; SaveVoice();});

        var names = new List<string> {T("Default microphone")};
        names.AddRange(Microphones());
        // A chosen microphone that is unplugged stays in the list, so the choice is not lost.
        if (settings.Microphone != "" && !names.Contains(settings.Microphone)) names.Add(settings.Microphone);
        var microphone = new ComboBox {ItemsSource = names, HorizontalAlignment = HorizontalAlignment.Stretch};
        microphone.SelectedIndex = settings.Microphone == "" ? 0 : names.IndexOf(settings.Microphone);
        // the list starts with "Default", so Windows device 0 is the second line
        var meter = new MicMeter(() => microphone.SelectedIndex <= 0 ? uint.MaxValue : (uint)(microphone.SelectedIndex - 1), () => settings.MicLevel, Sunset(), C(MpBorder)) {Margin = new Thickness(0, 8, 0, 0)};
        micMeter = meter;
        System.Windows.Automation.AutomationProperties.SetName(meter, "mic-meter");
        microphone.SelectionChanged += (_, _) => Run(() => {
            meter.Restart();
            if (microphone.SelectedIndex < 0) return;
            settings.Microphone = microphone.SelectedIndex == 0 ? "" : names[microphone.SelectedIndex];
            SaveVoice();
        });

        UIElement Level(string label, int value, int max, Action<int> changed)
        {
            var percent = Text(value + "%", 12, MpText, true);
            var head = new DockPanel {Margin = new Thickness(0, 14, 0, 4)};
            DockPanel.SetDock(percent, Dock.Right); head.Children.Add(percent);
            head.Children.Add(Text(label.ToUpperInvariant(), 10, MpMuted, true));
            var slider = new Slider {Minimum = 0, Maximum = max, Value = value, IsSnapToTickEnabled = true, TickFrequency = 5, IsMoveToPointEnabled = true};
            System.Windows.Automation.AutomationProperties.SetName(slider, label);
            slider.ValueChanged += (_, e) => Run(() => {var number = (int)Math.Round(e.NewValue); percent.Text = number + "%"; changed(number); SaveVoice();});
            return Vertical(head, slider);
        }

        var key = MpButton(choosingKey ? T("Press a key… (Esc to cancel)") : KeyName(settings.VoiceKey), () => {choosingKey = true; Render();}, "");
        System.Windows.Automation.AutomationProperties.SetName(key, "voice-key");
        if (choosingKey) {
            key.BorderBrush = C(MpPink);
            key.Loaded += (_, _) => key.Focus();
            key.PreviewKeyDown += (_, e) => {
                e.Handled = true;
                var pressed = e.Key == Key.System ? e.SystemKey : e.Key;
                var code = KeyInterop.VirtualKeyFromKey(pressed);
                choosingKey = false;
                // T opens the text chat and Enter sends it: they cannot be the talk key.
                if (pressed is Key.T or Key.Enter) Toast(T("This key is used by the text chat."));
                else if (pressed != Key.Escape && code is > 0 and < 255) {settings.VoiceKey = code; SaveVoice();}
                Render();
            };
        }
        key.ToolTip = T("Hold the key to talk. Changes apply at once, even while you play.");
        return Vertical(heading, enabled, Caption(T("Microphone")), microphone, meter,
            Level(T("Microphone level"), settings.MicLevel, 300, value => settings.MicLevel = value),
            Level(T("Voice volume"), settings.VoiceVolume, 200, value => settings.VoiceVolume = value),
            Caption(T("Push to talk")), key);
    }

    static string KeyName(int code)
    {
        var key = KeyInterop.KeyFromVirtualKey(code);
        return key is >= Key.D0 and <= Key.D9 ? ((int)key - (int)Key.D0).ToString() : key.ToString();
    }

    void SaveVoice()
    {
        store.Data.Settings.VoiceChanged = true;
        store.Save();
        WriteVoiceFiles();
    }

    // One file in every game the launcher knows: the mod looks next to its own preferences.
    void WriteVoiceFiles()
    {
        var settings = store.Data.Settings;
        if (!settings.VoiceChanged) return; // untouched: the mod keeps its own values
        var text = $"enabled={(settings.VoiceOn ? 1 : 0)}\nkey={settings.VoiceKey}\nvolume={settings.VoiceVolume}\ngain={settings.MicLevel}\ndevice={settings.Microphone}\n";
        foreach (var entry in store.Data.Launchers) {
            try {
                var folder = launch.GameDirectory(entry); // throws when the folder is not set yet
                if (Path.GetFileName(folder).Equals("bin", StringComparison.OrdinalIgnoreCase)) folder = Path.GetDirectoryName(folder) ?? folder;
                if (folder == "" || !Directory.Exists(folder)) continue;
                var mod = Path.Combine(folder, "mods", "LeoniXMultiplayer");
                Directory.CreateDirectory(mod);
                File.WriteAllText(Path.Combine(mod, "voice.ini"), text);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) {Log("Voice settings were not saved for " + entry.Name + ": " + error.Message);}
        }
    }
}

// ----- MainWindow.Updates -----
// Asks the website which build is the newest. Nothing is downloaded or run by the launcher itself.
public partial class MainWindow
{
    public const int AppBuild = 2; // raise it, and "build" in the site's update.json, with every release
    const string UpdateAddress = "https://leonix-multiplayer.com/update.json", SiteAddress = "https://leonix-multiplayer.com/";
    string updateNote = "";
    bool updateFound, checkingUpdate;

    UIElement UpdatePanel()
    {
        var version = Text($"LeoniX 0.1B  ·  {T("build")} {AppBuild}", 12, MpMuted);
        var button = updateFound
            ? Button(T("Download  ↗"), () => Link(SiteAddress), true)
            : Button(checkingUpdate ? T("Checking…") : T("Check for updates"), () => _ = RunAsync(() => CheckForUpdates()));
        button.IsEnabled = !checkingUpdate; button.Margin = new Thickness(0, 8, 0, 0); button.Padding = new Thickness(14, 8, 14, 8);
        var panel = Vertical(version, button);
        if (updateNote != "") {var note = Text(updateNote, 11, updateFound ? MpPink : MpMuted); note.Margin = new Thickness(0, 6, 0, 0); panel.Children.Add(note);}
        return panel;
    }

    sealed record Release(int Build, string Version, string[] Notes);

    // The newest release named by the site, or null when it could not be asked.
    async Task<Release?> NewestRelease()
    {
        try {
            using var client = new System.Net.Http.HttpClient {Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 64 * 1024};
            using var answer = JsonDocument.Parse(await client.GetStringAsync(UpdateAddress));
            var root = answer.RootElement;
            var version = root.TryGetProperty("version", out var named) ? named.GetString() ?? "" : "";
            // "notes" is optional: a few short lines about what is new.
            var notes = root.TryGetProperty("notes", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Take(6).Select(x => x.GetString() ?? "").Where(x => x != "").ToArray() : [];
            return new Release(root.GetProperty("build").GetInt32(), version, notes);
        }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException) {
            Log("Update check failed: " + error.Message);
            return null;
        }
    }

    // At startup it says nothing unless there really is a newer build.
    async Task CheckForUpdates(bool startup = false)
    {
        if (checkingUpdate) return;
        checkingUpdate = true; updateNote = ""; if (!startup) Render();
        Release? newest;
        try {newest = await NewestRelease();}
        finally {checkingUpdate = false;}
        updateFound = newest?.Build > AppBuild;
        updateNote = updateFound ? T($"A new version is available (build {newest!.Build}).")
            : startup ? "" : newest == null ? T("Could not check. Try again later.") : T("You have the latest version.");
        if (page == 4) Render();
        if (updateFound) UpdateWindow(newest!);
    }

    void UpdateWindow(Release release)
    {
        var window = new Window {Title = T("Update available"), Owner = this, Width = 420, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false, FontFamily = FontFamily};
        TextBlock Centered(string value, double size, string color, bool bold = false, double top = 0) {
            var text = Text(value, size, color, bold); text.TextAlignment = TextAlignment.Center; text.TextWrapping = TextWrapping.Wrap; text.Margin = new Thickness(0, top, 0, 0); return text;
        }
        var logo = new Image {Source = new BitmapImage(new Uri("pack://application:,,,/assets/logo.png")), Width = 64, Height = 64, HorizontalAlignment = HorizontalAlignment.Center,
            Effect = new System.Windows.Media.Effects.DropShadowEffect {Color = (Color)ColorConverter.ConvertFromString(MpPink), BlurRadius = 30, ShadowDepth = 0, Opacity = .7}};
        var badge = new Border {Child = new TextBlock {Text = $"{release.Version}  ·  {T("build")} {release.Build}".TrimStart(' ', '·'), FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White},
            Background = Sunset(), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 3, 12, 4), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0)};
        var body = Vertical(logo, Centered(T("A new version is here"), 22, MpText, true, 16), badge,
            Centered(T($"You have build {AppBuild}. Download the new one to keep playing with everyone."), 12.5, MpMuted, false, 14));
        if (release.Notes.Length > 0) {
            var notes = new StackPanel();
            notes.Children.Add(Text(T("WHAT'S NEW"), 10, MpMuted, true));
            foreach (var note in release.Notes) {var line = Text("•  " + note, 12, MpText); line.TextWrapping = TextWrapping.Wrap; line.Margin = new Thickness(0, 6, 0, 0); notes.Children.Add(line);}
            body.Children.Add(new Border {Child = notes, Background = C("#D9141124"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 11, 14, 12), Margin = new Thickness(0, 16, 0, 0)});
        }
        var download = Button(T("Download  ↗"), () => {window.Close(); Link(SiteAddress);});
        download.Background = Sunset(); download.Foreground = Brushes.White; download.BorderThickness = new Thickness(0); download.FontWeight = FontWeights.Bold; download.FontSize = 15; download.Padding = new Thickness(0, 12, 0, 12);
        download.HorizontalAlignment = HorizontalAlignment.Stretch; download.Margin = new Thickness(0, 20, 0, 0); download.IsDefault = true;
        var later = Button(T("Later"), () => window.Close());
        later.Background = Brushes.Transparent; later.BorderThickness = new Thickness(0); later.Foreground = C(MpMuted); later.HorizontalAlignment = HorizontalAlignment.Stretch; later.Margin = new Thickness(0, 6, 0, 0); later.IsCancel = true;
        body.Children.Add(download); body.Children.Add(later);
        var card = new Border {Child = body, Background = C("#191220"), CornerRadius = new CornerRadius(18), BorderBrush = C("#69526E"), BorderThickness = new Thickness(1), Padding = new Thickness(28, 28, 28, 18)};
        card.MouseLeftButtonDown += (_, e) => {if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) window.DragMove();};
        window.Content = card;
        updateWindow = window;
        window.Show();
    }
    Window? updateWindow;
}

// ----- MainWindow.About -----
public partial class MainWindow
{
    UIElement AboutPage()
    {
        TextBlock Centered(string value, double size, string color, bool bold = false, double top = 0) {
            var text = Text(value, size, color, bold); text.TextAlignment = TextAlignment.Center; text.Margin = new Thickness(0, top, 0, 0); return text;
        }
        static Color Rgb(string value) => (Color)ColorConverter.ConvertFromString(value);
        static System.Windows.Media.Effects.DropShadowEffect Glow(string color, double radius) => new() {Color = Rgb(color), BlurRadius = radius, ShadowDepth = 0, Opacity = .65};
        Border Card(UIElement child, Thickness padding, string edge) => new() {Child = child, Padding = padding, Background = C("#D9141124"), BorderBrush = C(edge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(18)};

        // the project: logo, name, what it is, links
        var logo = new Image {Source = new BitmapImage(new Uri("pack://application:,,,/assets/logo.png")), Width = 68, Height = 68, HorizontalAlignment = HorizontalAlignment.Center, Effect = Glow(MpPink, 34)};
        var name = Centered("LeoniX", 34, MpText, true, 8);
        var version = new Border {Child = new TextBlock {Text = "0.1B", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White}, Background = Sunset(), CornerRadius = new CornerRadius(10), Padding = new Thickness(11, 2, 11, 3), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0)};
        var links = new StackPanel {Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0)};
        var site = Button(T("Website  ↗"), () => Link("https://leonix-multiplayer.com"));
        site.Background = Sunset(); site.Foreground = Brushes.White; site.BorderThickness = new Thickness(0); site.FontWeight = FontWeights.Bold; site.FontSize = 13; site.Padding = new Thickness(22, 10, 22, 10); site.Margin = new Thickness(0, 0, 10, 0);
        var telegram = Button("Telegram  @LeonixMP  ↗", () => Link("https://t.me/LeonixMP"));
        telegram.FontSize = 13; telegram.Padding = new Thickness(18, 10, 18, 10); telegram.Foreground = C(MpText);
        var github = Button("GitHub  ↗", () => Link("https://github.com/knoxeer/LeoniX-launcher"));
        github.FontSize = 13; github.Padding = new Thickness(18, 10, 18, 10); github.Margin = new Thickness(10, 0, 0, 0); github.Foreground = C(MpText);
        links.Children.Add(site); links.Children.Add(telegram); links.Children.Add(github);
        var hero = Card(Vertical(logo, name, version,
            Centered(T("A free fan-made multiplayer: your own servers, up to 50 players, voice chat and mods."), 13, "#D8CBDF", false, 12),
            Centered(T("The launcher is open source (MIT license)."), 11.5, "#FF8DB8", true, 8),
            links), new Thickness(26, 20, 26, 20), "#4A2A55");

        // the people who make it
        var heading = Centered(T("AUTHORS"), 11, "#FF8DB8", true, 18);
        var authors = new System.Windows.Controls.Primitives.UniformGrid {Rows = 1, Margin = new Thickness(-7, 10, -7, 0)};
        foreach (var (nick, from, to) in new[] {("Knoxeer", "#FF3E8C", "#FF9C3C"), ("TheVild", "#7C5CFF", "#2FD3E0")}) {
            var gradient = new LinearGradientBrush(Rgb(from), Rgb(to), 45);
            var avatar = new Grid {Width = 58, Height = 58, Margin = new Thickness(0, 0, 16, 0), Effect = Glow(from, 22)};
            avatar.Children.Add(new System.Windows.Shapes.Ellipse {Fill = gradient});
            avatar.Children.Add(new TextBlock {Text = nick[..1], FontSize = 26, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center});
            var words = Vertical(Text(nick, 20, MpText, true), Text(T("Author of LeoniX"), 12, MpMuted)); words.VerticalAlignment = VerticalAlignment.Center;
            var person = new StackPanel {Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center};
            person.Children.Add(avatar); person.Children.Add(words);
            var card = Card(person, new Thickness(18, 16, 18, 16), "#322C50"); card.Margin = new Thickness(7, 0, 7, 0);
            card.MouseEnter += (_, _) => card.BorderBrush = gradient;
            card.MouseLeave += (_, _) => card.BorderBrush = C("#322C50");
            authors.Children.Add(card);
        }

        var page5 = Vertical(hero, heading, authors,
            Centered(T("LeoniX is an unofficial fan project. It is not affiliated with or endorsed by the developers or publishers of any game. All trademarks belong to their owners."), 10.5, "#B3A6C4", false, 14),
            Centered("© 2026 LeoniX Multiplayer", 10.5, "#B3A6C4", false, 4));
        page5.MaxWidth = 660;
        return page5;
    }
}

// ----- MainWindow.BundledMultiplayer -----
// LeoniX Multiplayer ships inside the launcher: it is added to the mods already ticked.
public partial class MainWindow
{
    static string Framework(string folder) => Path.Combine(AppContext.BaseDirectory, "leonix_framework", folder);

    // Всё из leonix_framework добавляется с галочкой один раз: DLL из dll_mods и карты из custom_maps.
    void AddBundled()
    {
        var mods = Directory.Exists(Framework("dll_mods")) ? Directory.GetFiles(Framework("dll_mods"), "*.dll") : [];
        foreach (var file in mods) AddOnce(Path.GetFileNameWithoutExtension(file), name => {
            if (store.Data.Mods.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return;
            var check = Validation.Mod(file);
            if (store.Data.Mods.Any(x => x.Sha256 == check.Sha256)) return;
            var mod = launch.AddMod(file, name, "");
            mod.Sources = [file];
            if (mod.Api != "unknown") launch.Toggle(mod);
        });
        var packs = Directory.Exists(Framework("custom_maps")) ? Directory.GetFiles(Framework("custom_maps"), "*.lxmap") : [];
        foreach (var file in packs) AddOnce(Path.GetFileNameWithoutExtension(file), name => {
            if (store.Data.Maps.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return;
            // Уже выбранную игроком карту не отключаем: в игре может быть только одна.
            var chosen = store.Data.Maps.FirstOrDefault(x => x.Enabled);
            var service = new MapService(store);
            service.Import(file);
            if (chosen != null) service.Toggle(chosen, true);
        });
    }

    void AddOnce(string name, Action<string> add)
    {
        if (store.Data.Bundled.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
        try {add(name); store.Data.Bundled.Add(name); store.Save();}
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException) {Log(name + ": " + error.Message);}
    }

    ModEntry? Multiplayer() => store.Data.Mods.FirstOrDefault(x => LaunchService.IsMultiplayer(x) && File.Exists(store.ModFile(x)));

    void AddMultiplayerOnFirstRun()
    {
        // A player who unticked it keeps that choice.
        if (Multiplayer() == null) EnsureMultiplayer();
    }

    bool EnsureMultiplayer()
    {
        try {
            var mod = Multiplayer();
            if (mod == null) {
                var file = Path.Combine(Framework("dll_mods"), "LeoniX Multiplayer.dll");
                if (!File.Exists(file)) file = Path.Combine(launch.Components, "LeoniX.Multiplayer.dll");
                var check = Validation.Mod(file);
                // An entry whose copy was deleted is replaced, not duplicated.
                store.Data.Mods.RemoveAll(x => LaunchService.IsMultiplayer(x) || x.Sha256 == check.Sha256);
                mod = launch.AddMod(file, "LeoniX Multiplayer", T("Multiplayer"));
                // A newer launcher brings a newer file, which is then picked up automatically.
                mod.Sources = [file];
            }
            if (!mod.Enabled) launch.Toggle(mod);
            store.Save();
            return true;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException) {
            Log(error.Message);
            Toast(T("The multiplayer module is not included. Add LeoniX Multiplayer.dll on the Mods tab."));
            return false;
        }
    }
}

// ----- MainWindow.Maps -----
public partial class MainWindow
{
    void AddMapRows(StackPanel rows)
    {
        var maps = new MapService(store);
        var head = new DockPanel {Margin = new Thickness(0, 0, 0, 12)};
        var add = Button(T("+ Add map"), () => {
            var picker = new OpenFolderDialog {Title = T("Map folder")};
            if (picker.ShowDialog(this) != true) return;
            var map = maps.Import(picker.FolderName);
            Render();
            Toast(T("Map added: ") + map.Name);
        });
        DockPanel.SetDock(add, Dock.Right); head.Children.Add(add);
        var caption = Text(T("Maps"), 17, "#F5E8F5", true); caption.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(caption);
        rows.Children.Add(head);
        foreach (var map in store.Data.Maps) {
            var row = new Grid {MinHeight = 68, Background = C("#4F9B91AC"), Margin = new Thickness(0, 0, 0, 14)};
            row.SizeChanged += (_, e) => row.Clip = new RectangleGeometry(new Rect(e.NewSize), 12, 12);
            row.ColumnDefinitions.Add(new ColumnDefinition());
            foreach (var width in new[] {28, 44, 44, 48, 54}) row.ColumnDefinitions.Add(new ColumnDefinition {Width = new GridLength(width)});
            var name = Text(map.Name, 16, "#FFFFFF");
            name.TextWrapping = TextWrapping.NoWrap; name.TextTrimming = TextTrimming.CharacterEllipsis;
            // Под названием папка карты.
            var shown = MapService.SourceFolder(map);
            var hint = Text(shown != "" ? shown : T("Path not saved: add the map folder again."), 11, "#CDC5D5");
            hint.TextWrapping = TextWrapping.Wrap; hint.Margin = new Thickness(2, 5, 0, 0);
            var copy = Vertical(name, hint);
            copy.Margin = new Thickness(16, 9, 16, 10); copy.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(copy);
            AddStatus(row, copy, () => MapStatus(maps, map), () => ReloadMap(maps, map), () => UnloadMap(maps, map));
            var gear = ReferenceButton(new TextBlock {Text = "\uE713", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 22, Foreground = C("#FAF8FC")}, () => EditMapDialog(maps, map));
            gear.Width = 36; gear.Height = 36; gear.VerticalAlignment = VerticalAlignment.Center;
            gear.ToolTip = T("Map settings");
            Grid.SetColumn(gear, 4);
            row.Children.Add(gear);
            var toggle = SquareCheck(map.Enabled, () => {maps.Toggle(map, !map.Enabled); Render();});
            toggle.ToolTip = map.Enabled ? T("Disable map") : T("Enable map");
            Grid.SetColumn(toggle, 5);
            row.Children.Add(toggle);
            var context = new ContextMenu();
            var remove = new MenuItem {Header = T("Delete map")};
            remove.Click += (_, _) => Run(() => {maps.Remove(map); Render();});
            context.Items.Add(remove);
            row.ContextMenu = context;
            rows.Children.Add(row);
        }
        if (store.Data.Maps.Count == 0) rows.Children.Add(Note(T("Press Add map and choose the map folder.")));
    }
}

// ----- MainWindow.MapSettings -----
public partial class MainWindow
{
    void EditMapDialog(MapService maps, MapPack map)
    {
        Dialog(T("Map settings"), (body, dialog, save) => {
            var name = Field(body, T("Name"), map.Name);
            var current = MapService.SourceFolder(map);
            var folder = Field(body, T("Map folder"), current);
            body.Children.Add(Button(T("Choose folder"), () => {
                var picker = new OpenFolderDialog {Title = T("Map folder")};
                if (picker.ShowDialog(this) == true) folder.Text = picker.FolderName;
            }));
            save.Click += (_, _) => Run(() => {
                var title = Validation.Name(name.Text);
                var path = folder.Text.Trim().Trim('"');
                if (path != "" && !System.IO.Directory.Exists(path)) throw new System.IO.InvalidDataException(T("Enter the map folder."));
                // Карта пересобирается, если выбрана другая папка или файлы в ней стали новее.
                var built = System.IO.Path.Combine(maps.Folder(map), "lxmap.dll");
                var changed = path != "" && (!string.Equals(path, current, StringComparison.OrdinalIgnoreCase)
                    || MapService.SourceTime(path) > System.IO.File.GetLastWriteTimeUtc(built));
                if (changed) maps.Import(path, map, title);
                else {map.Name = title; if (path != "") map.Source = System.IO.Path.GetFullPath(path); store.Save();}
                dialog.Close(); Render();
            });
        });
    }
}

// ----- MainWindow.HotReload -----
// Автозамена: у мода есть пути к скомпилированным DLL (ModEntry.Sources). Появилась сборка новее копии в
// библиотеке — обновляем копию и, если игра запущена этим лаунчером, меняем DLL в ней без перезапуска.
public partial class MainWindow
{
    readonly DispatcherTimer hotTimer = new() {Interval = TimeSpan.FromSeconds(1)};
    readonly HashSet<string> hotReported = [];
    bool hotBusy;

    void StartHotReload()
    {
        hotTimer.Tick += async (_, _) => {
            UpdateStatus();
            if (hotBusy) return;
            hotBusy = true;
            try {await ApplyNewBuilds(hotAdmin);} finally {hotBusy = false;}
        };
        hotTimer.Start();
    }

    // ----- Состояние в игре: зелёная точка, время инъекции и кнопка горячей перезагрузки -----
    readonly record struct RowStatus(bool InGame, string Text);
    readonly List<Action> statusRows = [];
    AdminControl? sharedAdmin;
    AdminControl hotAdmin => sharedAdmin ??= new AdminControl(store.Folder);
    AdminState? gameState;
    List<(string Hash, DateTime At)> injected = [];
    readonly Dictionary<string, (long Length, DateTime Written, string Hash)> hashes = new(StringComparer.OrdinalIgnoreCase);

    string CachedHash(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists) return "";
        if (hashes.TryGetValue(file, out var known) && known.Length == info.Length && known.Written == info.LastWriteTimeUtc) return known.Hash;
        var hash = Validation.Hash(file);
        hashes[file] = (info.Length, info.LastWriteTimeUtc, hash);
        return hash;
    }

    // Игра кладёт копию каждой внедрённой DLL в папку сессии loaded: по ней видно, какие байты и когда в неё попали.
    void ReadGame()
    {
        gameState = hotAdmin.ReadState();
        if (gameState == null) {injected = []; return;}
        var loaded = Path.Combine(hotAdmin.DirectoryPath, "loaded");
        injected = !Directory.Exists(loaded) ? [] : new DirectoryInfo(loaded).GetFiles("*.dll").Select(file => (CachedHash(file.FullName), file.CreationTime)).ToList();
    }

    DateTime? InjectedTime(string hash) => injected.Where(x => x.Hash == hash).Select(x => (DateTime?)x.At).Max();
    AdminModule? InGame(string file) => gameState?.Modules.FirstOrDefault(m => string.Equals(Path.GetFullPath(m.File), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase));
    static FileInfo? Build(ModEntry mod) => mod.Sources.Select(path => new FileInfo(path)).Where(file => file.Exists).MaxBy(file => file.LastWriteTimeUtc);
    static string When(DateTime at) => at.ToString(at.Date == DateTime.Today ? "HH:mm:ss" : "dd.MM HH:mm");

    void Remember(DateTime? at, DateTime? known, Action<DateTime> keep)
    {
        if (at == null || known != null && at <= known) return;
        keep(at.Value); store.Save();
    }

    string LastTime(DateTime? at) => at is {} time ? T("Not in game · last injected ") + When(time) : T("Not in game · never injected");

    RowStatus ModStatus(ModEntry mod)
    {
        var library = store.ModFile(mod);
        if (InGame(library) == null) return new(false, LastTime(mod.InjectedAt));
        var at = InjectedTime(mod.Sha256);
        Remember(at, mod.InjectedAt, time => mod.InjectedAt = time);
        if (at == null) return new(true, T("In game · an older build is running"));
        var build = Build(mod);
        var same = build == null || CachedHash(build.FullName) == mod.Sha256;
        return new(true, T("In game · injected ") + When(at.Value) + " · " + (same ? T("same DLL") : T("new build waiting")));
    }

    RowStatus MapStatus(MapService maps, MapPack map)
    {
        var change = Path.Combine(maps.Engine(), "lxswitch.dll");
        if (!map.Enabled || InGame(change) == null) return new(false, LastTime(map.InjectedAt));
        var onMap = InGame(Path.Combine(maps.Folder(map), "lxmap.dll")) != null;
        var at = InjectedTime(map.ModSha256) ?? InjectedTime(CachedHash(change));
        Remember(at, map.InjectedAt, time => map.InjectedAt = time);
        return new(true, (onMap ? T("You are on the map") : T("Connected (F4)")) + (at is {} time ? T(" · injected ") + When(time) : ""));
    }

    void AddStatus(Grid row, StackPanel copy, Func<RowStatus> read, Func<Task> reload, Func<Task> unload)
    {
        var line = Text("", 11, "#CDC5D5"); line.Margin = new Thickness(2, 4, 0, 0); line.TextWrapping = TextWrapping.Wrap;
        copy.Children.Add(line);
        var dot = new System.Windows.Shapes.Ellipse {Width = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center};
        Grid.SetColumn(dot, 1);
        row.Children.Add(dot);
        var button = ReferenceButton(new TextBlock {Text = "\uE72C", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 20, Foreground = C("#FAF8FC")}, () => _ = RunAsync(reload));
        button.Width = 36; button.Height = 36; button.VerticalAlignment = VerticalAlignment.Center;
        button.ToolTip = T("Hot reload in game");
        Grid.SetColumn(button, 2);
        row.Children.Add(button);
        var eject = ReferenceButton(new TextBlock {Text = "\uE7E8", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 20, Foreground = C("#FAF8FC")}, () => _ = RunAsync(unload));
        eject.Width = 36; eject.Height = 36; eject.VerticalAlignment = VerticalAlignment.Center;
        eject.ToolTip = T("Unload from the game");
        Grid.SetColumn(eject, 3);
        row.Children.Add(eject);
        void Show()
        {
            var status = read();
            eject.IsEnabled = status.InGame;
            eject.Opacity = status.InGame ? 1 : .3;
            line.Text = status.Text;
            line.Foreground = C(status.InGame ? "#8BF0A0" : "#A79FB4");
            dot.Fill = C(status.InGame ? "#3DDC68" : "#55FFFFFF");
            dot.ToolTip = status.InGame ? T("Running in the game") : T("Not in the game now");
        }
        statusRows.Add(Show);
        Refresh(Show);
    }

    // Файл в этот момент может переписываться сборкой: тогда обновим строку через секунду.
    void Refresh(Action show)
    {
        try {if (gameState == null) ReadGame(); show();}
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    void UpdateStatus()
    {
        try {ReadGame();}
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {return;}
        foreach (var show in statusRows) Refresh(show);
    }

    async Task ReloadMod(ModEntry mod)
    {
        if (hotBusy) {Toast(T("A swap is already running, wait.")); return;}
        hotBusy = true;
        try {
            var library = store.ModFile(mod);
            var build = Build(mod) ?? new FileInfo(library);
            var check = Validation.Mod(build.FullName);
            if (check.Api != mod.Api) throw new InvalidDataException("The build has a different API: " + check.Api);
            ReadGame();
            var loaded = InGame(library);
            var changed = check.Sha256 != mod.Sha256;
            var absent = loaded == null && gameState != null;  // игра идёт без этого мода: загружаем
            if (!changed && !absent && (loaded == null || InjectedTime(mod.Sha256) != null)) {
                Log(mod.Name + ": " + T("same DLL, the bytes did not change."));
                Toast(mod.Name + T(": same DLL, not reloaded"));
                return;
            }
            if (changed) {
                File.Copy(build.FullName, library, true);
                mod.Sha256 = Validation.Hash(library);
                store.Save();
            }
            if (absent) {
                await hotAdmin.Execute("load", null, library);
                Log(mod.Name + ": loaded into the game.");
                Toast(mod.Name + T(": loaded into the game"));
                return;
            }
            if (loaded == null) {Toast(mod.Name + T(": not in game, the new build loads at start")); return;}
            await hotAdmin.Execute("replace", loaded, library);
            Log(mod.Name + ": new build swapped into the running game.");
            Toast(mod.Name + T(": reloaded in game"));
        } finally {hotBusy = false; UpdateStatus();}
    }

    async Task Unload(string name, string file)
    {
        if (hotBusy) {Toast(T("A swap is already running, wait.")); return;}
        hotBusy = true;
        try {
            ReadGame();
            if (InGame(file) is not {} loaded) {Toast(name + T(": not in the game")); return;}
            await hotAdmin.Execute("unload", loaded);
            Log(name + ": unloaded from the game.");
            Toast(name + T(": unloaded from the game"));
        } finally {hotBusy = false; UpdateStatus();}
    }

    Task UnloadMod(ModEntry mod) => Unload(mod.Name, store.ModFile(mod));

    // С выгруженной картой F4 больше не вернул бы в город, поэтому сначала возвращаемся.
    Task UnloadMap(MapService maps, MapPack map)
    {
        ReadGame();
        if (InGame(Path.Combine(maps.Folder(map), "lxmap.dll")) == null) return Unload(map.Name, Path.Combine(maps.Engine(), "lxswitch.dll"));
        Toast(map.Name + T(": press F4 to return to the city first"));
        return Task.CompletedTask;
    }

    // Модуль переключения помнит отпечаток карты с запуска игры, поэтому изменённую карту пересобираем только без игры.
    async Task ReloadMap(MapService maps, MapPack map)
    {
        ReadGame();
        var change = Path.Combine(maps.Engine(), "lxswitch.dll");
        // Модуль уже был в этой игре и выгружен: загружаем обратно.
        if (gameState != null && map.Enabled && InGame(change) == null && InjectedTime(CachedHash(change)) != null) {
            await hotAdmin.Execute("load", null, change);
            Toast(map.Name + T(": connected (F4)"));
            UpdateStatus();
            return;
        }
        var built = Path.Combine(maps.Folder(map), "lxmap.dll");
        var changed = map.Source != "" && (File.Exists(map.Source) || Directory.Exists(map.Source)) && MapService.SourceTime(map.Source) > File.GetLastWriteTimeUtc(built);
        if (!changed) Toast(map.Name + T(": same DLL, not reloaded"));
        else if (gameState != null) Toast(map.Name + T(": the map files changed. Close the game and press again"));
        else {maps.Import(map.Source, map, map.Name); Render(); Toast(map.Name + T(": rebuilt"));}
    }

    async Task ApplyNewBuilds(AdminControl admin)
    {
        foreach (var mod in store.Data.Mods.ToList()) {
            FileInfo? build = null;
            try {
                var library = store.ModFile(mod);
                if (!File.Exists(library)) continue;
                build = mod.Sources.Select(path => new FileInfo(path)).Where(file => file.Exists).MaxBy(file => file.LastWriteTimeUtc);
                // Пауза в пару секунд: компоновщик должен успеть дописать файл.
                if (build == null || build.LastWriteTimeUtc <= File.GetLastWriteTimeUtc(library) || DateTime.UtcNow - build.LastWriteTimeUtc < TimeSpan.FromSeconds(2)) continue;
                var game = admin.ReadState();
                if (game?.Busy == true) return;
                var check = Validation.Mod(build.FullName);
                if (check.Api != mod.Api) throw new InvalidDataException("the build has a different API: " + check.Api);
                if (check.Sha256 == mod.Sha256) {File.SetLastWriteTimeUtc(library, build.LastWriteTimeUtc); continue;}
                File.Copy(build.FullName, library, true);
                mod.Sha256 = Validation.Hash(library);
                store.Save();
                var loaded = game?.Modules.FirstOrDefault(m => string.Equals(Path.GetFullPath(m.File), library, StringComparison.OrdinalIgnoreCase));
                if (loaded == null) {Log(mod.Name + ": new build, it will be used when the game starts."); continue;}
                await admin.Execute("replace", loaded, library);
                Log(mod.Name + ": new build swapped into the running game.");
                Toast(mod.Name + T(": replaced in game"));
            } catch (Exception error) {
                // Файл может ещё писаться — повторим через секунду, но в журнал пишем об этом один раз.
                if (hotReported.Add(mod.Id + build?.LastWriteTimeUtc.Ticks + error.Message)) Log(mod.Name + ": automatic swap failed: " + error.Message);
            }
        }
    }
}

// ----- BackdropArt -----
// Original vector artwork: scales with the window without enlarging a screenshot.
static class BackdropArt
{
    public static ImageSource Source { get; } = Create(1000);
    public static ImageSource LightSource { get; } = CreateLight(1000);
    public static ImageSource Hero { get; } = Create(650);
    static SolidColorBrush Brush(string color) => new(Theme.Map(color));
    static LinearGradientBrush Gradient(params (string Color, double Offset)[] stops) => new(
        new GradientStopCollection(stops.Select(s => new GradientStop(Theme.Map(s.Color), s.Offset))),
        new Point(0, 0), new Point(0, 1));

    static ImageSource Create(double height)
    {
        const double width = 1600;
        var drawing = new DrawingGroup {ClipGeometry = new RectangleGeometry(new Rect(0, 0, width, height))};
        using (var dc = drawing.Open()) {
            dc.DrawRectangle(Gradient(("#221B40", 0), ("#67517F", .35), ("#BE7C9B", .63), ("#E3AA98", .80), ("#C08B94", 1)), null, new Rect(0, 0, width, height));
            var halo = new RadialGradientBrush(new GradientStopCollection {new(Brush("#55FFD3AC").Color, 0), new(Colors.Transparent, 1)});
            dc.DrawEllipse(halo, null, new Point(1100, height * .64), 550, height * .57);
            dc.DrawEllipse(Brush("#F0E2B7AF"), null, new Point(1100, height * .68), 81, 81);
            foreach (var cloud in new[] {(210d, .39, 300d), (1250d, .31, 380d), (800d, .56, 350d)}) {
                dc.DrawEllipse(Brush("#146B496E"), null, new Point(cloud.Item1, height * cloud.Item2), cloud.Item3, 12);
                dc.DrawEllipse(Brush("#0DFFD4BD"), null, new Point(cloud.Item1 + 80, height * cloud.Item2 + 12), cloud.Item3 * .8, 5);
            }
            var horizon = height * .77;
            dc.DrawRectangle(Gradient(("#78607F", 0), ("#302B50", .52), ("#17182F", 1)), null, new Rect(0, horizon, width, height - horizon));
            var random = new Random(41);
            for (var i = 0; i < 140; i++) {
                var depth = random.NextDouble();
                var y = horizon + 4 + depth * (height - horizon);
                var x = 1080 + (random.NextDouble() - .5) * (55 + depth * 480);
                dc.DrawRoundedRectangle(Brush(i % 3 == 0 ? "#407F728E" : "#32E9B6AE"), null, new Rect(x, y, 8 + random.NextDouble() * (18 + depth * 100), 1 + depth * 2), 1, 1);
            }
            var skyline = Brush("#5D352B4A");
            for (var i = 0; i < 36; i++) {
                var towerHeight = 6 + random.NextDouble() * 36;
                dc.DrawRectangle(skyline, null, new Rect(430 + i * 23, horizon - towerHeight, 14 + random.NextDouble() * 9, towerHeight));
            }
            dc.DrawLine(new Pen(Brush("#79755A7C"), 2), new Point(0, horizon), new Point(width, horizon));
            Palm(dc, 100, height + 50, 350, height * .21, .96, "#E01A1830");
            Palm(dc, -50, height + 80, 60, height * .04, 1.20, "#F016152A");
            Palm(dc, 1530, height + 50, 1390, height * .16, 1.10, "#E51A182F");
            Palm(dc, 1630, height + 80, 1550, height * .48, .65, "#F018172C");
            Palm(dc, 440, height + 45, 510, height * .73, .38, "#A728233E");
            var vignette = new LinearGradientBrush(new GradientStopCollection {new(Brush("#A30C0915").Color, 0), new(Colors.Transparent, .13), new(Colors.Transparent, .83), new(Brush("#6B0C0915").Color, 1)}, new Point(0, 0), new Point(1, 0));
            dc.DrawRectangle(vignette, null, new Rect(0, 0, width, height));
            dc.DrawRectangle(Gradient(("#680C0915", 0), ("#000C0915", .22), ("#000C0915", .72), ("#8C0C0915", 1)), null, new Rect(0, 0, width, height));
        }
        drawing.Freeze();
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    // A bright morning version of the same view; its colors are final, not translated by the theme.
    static ImageSource CreateLight(double height)
    {
        const double width = 1600;
        static Color Rgb(string value) => (Color)ColorConverter.ConvertFromString(value);
        static SolidColorBrush Solid(string value) => new(Rgb(value));
        static LinearGradientBrush Down(params (string Color, double Offset)[] stops) => new(new GradientStopCollection(stops.Select(s => new GradientStop(Rgb(s.Color), s.Offset))), new Point(0, 0), new Point(0, 1));
        var drawing = new DrawingGroup {ClipGeometry = new RectangleGeometry(new Rect(0, 0, width, height))};
        using (var dc = drawing.Open()) {
            var horizon = height * .77;
            dc.DrawRectangle(Down(("#FFF9F6", 0), ("#FFEDEF", .35), ("#FFDCE6", .62), ("#FFD9C7", 1)), null, new Rect(0, 0, width, horizon));
            var halo = new RadialGradientBrush(new GradientStopCollection {new(Rgb("#90FFC79A"), 0), new(Rgb("#00FFC79A"), 1)});
            dc.DrawEllipse(halo, null, new Point(1100, height * .66), 520, height * .5);
            dc.DrawEllipse(Down(("#FFD27A", 0), ("#FF8FB0", 1)), null, new Point(1100, height * .68), 90, 90);
            dc.DrawRectangle(Down(("#F3D8EE", 0), ("#E9DDFB", .5), ("#F6F0FF", 1)), null, new Rect(0, horizon, width, height - horizon));
            var random = new Random(41);
            for (var i = 0; i < 110; i++) {
                var depth = random.NextDouble();
                var y = horizon + 4 + depth * (height - horizon);
                var x = 1080 + (random.NextDouble() - .5) * (55 + depth * 480);
                dc.DrawRoundedRectangle(Solid(i % 3 == 0 ? "#B0FFFFFF" : "#70FFA8B8"), null, new Rect(x, y, 8 + random.NextDouble() * (18 + depth * 100), 1 + depth * 2), 1, 1);
            }
            var skyline = Solid("#40B57FB0");
            for (var i = 0; i < 36; i++) {
                var towerHeight = 6 + random.NextDouble() * 36;
                dc.DrawRectangle(skyline, null, new Rect(430 + i * 23, horizon - towerHeight, 14 + random.NextDouble() * 9, towerHeight));
            }
            // one faint layer: drawn opaque and faded together, so the fronds do not add up into dark spots
            dc.PushOpacity(.17);
            var palm = Solid("#B0508A");
            Palm(dc, 100, height + 50, 350, height * .21, .96, palm);
            Palm(dc, -50, height + 80, 60, height * .04, 1.20, palm);
            Palm(dc, 1530, height + 50, 1390, height * .16, 1.10, palm);
            Palm(dc, 1630, height + 80, 1550, height * .48, .65, palm);
            Palm(dc, 440, height + 45, 510, height * .73, .38, palm);
            dc.Pop();
        }
        drawing.Freeze();
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    static void Palm(DrawingContext dc, double baseX, double baseY, double crownX, double crownY, double scale, string color) => Palm(dc, baseX, baseY, crownX, crownY, scale, Brush(color));
    static void Palm(DrawingContext dc, double baseX, double baseY, double crownX, double crownY, double scale, SolidColorBrush fill)
    {
        var trunk = new StreamGeometry();
        using (var path = trunk.Open()) {
            path.BeginFigure(new Point(baseX - 17 * scale, baseY), true, true);
            path.BezierTo(new Point(baseX + 22, baseY * .66 + crownY * .34), new Point(crownX - 25, crownY + 90), new Point(crownX - 5 * scale, crownY), true, false);
            path.LineTo(new Point(crownX + 5 * scale, crownY), true, false);
            path.BezierTo(new Point(crownX + 5, crownY + 110), new Point(baseX + 42, baseY * .66 + crownY * .34), new Point(baseX + 17 * scale, baseY), true, false);
        }
        dc.DrawGeometry(fill, null, trunk);
        foreach (var frond in new[] {(-290d, 115d), (-270d, -10d), (-170d, -100d), (-70d, -135d), (100d, -110d), (240d, -30d), (300d, 90d), (180d, 210d), (-120d, 220d)}) {
            var start = new Point(crownX, crownY);
            var end = new Point(crownX + frond.Item1 * scale, crownY + frond.Item2 * scale);
            var control = new Point(crownX + frond.Item1 * .57 * scale, crownY + (frond.Item2 - 150) * .6 * scale);
            var spine = new StreamGeometry();
            using (var p = spine.Open()) {p.BeginFigure(start, false, false); p.QuadraticBezierTo(control, end, true, false);}
            dc.DrawGeometry(null, new Pen(fill, 4 * scale), spine);
            for (var leaf = 1; leaf < 20; leaf++) {
                var t = leaf / 20d;
                var point = Quadratic(start, control, end, t);
                var next = Quadratic(start, control, end, Math.Min(1, t + .045));
                var tangent = next - point;
                if (tangent.Length == 0) continue;
                tangent.Normalize();
                var normal = new Vector(-tangent.Y, tangent.X);
                var length = (22 + 75 * Math.Sin(Math.PI * t)) * scale;
                foreach (var side in new[] {-1, 1}) {
                    var tip = point + tangent * (length * .46) + normal * (length * side);
                    tip.Y += 24 * scale * t;
                    var blade = new StreamGeometry();
                    using (var p = blade.Open()) {
                        p.BeginFigure(point, true, true);
                        p.QuadraticBezierTo(point + normal * (length * side * .35) - tangent * (13 * scale), tip, true, false);
                        p.QuadraticBezierTo(point + normal * (length * side * .30) + tangent * (17 * scale), next, true, false);
                    }
                    dc.DrawGeometry(fill, null, blade);
                }
            }
        }
    }
    static Point Quadratic(Point a, Point b, Point c, double t) => new(
        (1 - t) * (1 - t) * a.X + 2 * (1 - t) * t * b.X + t * t * c.X,
        (1 - t) * (1 - t) * a.Y + 2 * (1 - t) * t * b.Y + t * t * c.Y);
}

}

// ==================== Multiplayer page ====================
namespace LeoniX
{
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Text.Json;
using LeoniX.Services;
using Validation = LeoniX.Services.Validation;
using System.Windows.Media.Animation;

// ----- MainWindow.Multiplayer -----
// Вкладка «Мультиплеер»: список серверов, игроки онлайн, общий чат, пинг и подключение.
// Оформление повторяет прежний отдельный лаунчер Leonix Multiplayer.
public partial class MainWindow
{
    const string MpBack = "#0C0D18", MpCard = "#D616182C", MpRaised = "#212440", MpBorder = "#2C3050", MpInput = "#0B0C17",
        MpText = "#ECEDF6", MpMuted = "#9296B8", MpDim = "#62668A", MpPink = "#FF3E8C", MpSelect = "#35305F", MpGreen = "#34D399",
        MpYellow = "#FBBF24", MpRed = "#F87171";

    readonly DispatcherTimer pingTimer = new() {Interval = TimeSpan.FromSeconds(4)};
    readonly Dictionary<string, JsonElement> serverDetails = [];
    readonly Dictionary<string, List<(string Nick, int Ping)>> serverPings = [];
    bool selectFirst;
    readonly Dictionary<string, List<int>> pingHistory = [];
    List<string> internetServers = [];
    readonly LocalServer localServer = new();
    bool internetTab = true, internetLoading, internetFailed, onlyPlayers, onlyOnline = true, pinging, multiplayerStarted;
    string serverSearch = "", modeFilter = "";
    FrameworkElement? multiplayerRoot;
    StackPanel? serverRows, playerRows, infoRows;
    TextBlock? playerCount, pingLabel, statusLeft, statusRight;
    Canvas? pingGraph;
    ScrollViewer? chatScroll;
    Button? playButton, copyButton;

    static LinearGradientBrush Sunset() => new((Color)ColorConverter.ConvertFromString("#FF3E8C"), (Color)ColorConverter.ConvertFromString("#FF9C3C"), 0);
    IEnumerable<string> ShownList() => internetTab ? internetServers : store.Data.Servers;
    ServerInfo? Info(string address) => servers.FirstOrDefault(x => x.Address == address);

    TextBlock Cell(string value, double size = 12, string color = MpText, bool bold = false)
    {
        var text = Text(value, size, color, bold);
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.VerticalAlignment = VerticalAlignment.Center;
        return text;
    }
    static Border Panel(UIElement child, Thickness? padding = null) => new() {Child = child, Padding = padding ?? new Thickness(14), Background = C(MpCard), BorderBrush = C(MpBorder), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11)};
    // Прокрутка колесом без системной светлой полосы.
    static ScrollViewer Scroll(UIElement content) => new() {Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden};
    static void Place(Grid grid, UIElement element, int column = 0, int row = 0) {Grid.SetColumn(element, column); Grid.SetRow(element, row); grid.Children.Add(element);}
    static Grid Columns(params double[] widths)
    {
        // Положительное число — ширина в пикселях, отрицательное — доля свободного места.
        var grid = new Grid();
        foreach (var width in widths) grid.ColumnDefinitions.Add(new ColumnDefinition {Width = width < 0 ? new GridLength(-width, GridUnitType.Star) : new GridLength(width)});
        return grid;
    }
    Button MpButton(string label, Action action, string? glyph = null)
    {
        var button = Button(label, action);
        if (glyph != null) button.Content = Glyphed(glyph, label);
        button.Background = C(MpRaised); button.BorderBrush = C(MpBorder); button.Foreground = C(MpText);
        button.Padding = new Thickness(12, 8, 12, 8); button.HorizontalAlignment = HorizontalAlignment.Stretch;
        return button;
    }
    static StackPanel Glyphed(string glyph, string label)
    {
        var panel = new StackPanel {Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center};
        panel.Children.Add(new TextBlock {Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, label == "" ? 0 : 8, 0)});
        if (label != "") panel.Children.Add(new TextBlock {Text = label, VerticalAlignment = VerticalAlignment.Center});
        return panel;
    }
    // Поле ввода со скруглённой рамкой и подсказкой внутри.
    (Border Frame, TextBox Box) MpField(string hint, string value, int max = 253)
    {
        var box = new TextBox {Text = value, MaxLength = max, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = C(MpText), Padding = new Thickness(9, 7, 9, 7), VerticalAlignment = VerticalAlignment.Center};
        var cue = Cell(hint, 12, MpDim); cue.Margin = new Thickness(12, 0, 8, 0); cue.IsHitTestVisible = false;
        cue.Visibility = value == "" ? Visibility.Visible : Visibility.Collapsed;
        box.TextChanged += (_, _) => cue.Visibility = box.Text == "" ? Visibility.Visible : Visibility.Collapsed;
        var grid = new Grid(); grid.Children.Add(cue); grid.Children.Add(box);
        return (new Border {Child = grid, Background = C(MpInput), BorderBrush = C(MpBorder), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), MinHeight = 34}, box);
    }

    void StartServerTimers()
    {
        if (multiplayerStarted) return;
        multiplayerStarted = true;
        pingTimer.Tick += async (_, _) => await PingSelected();
        pingTimer.Start();
        PageViewport.SizeChanged += (_, _) => FitMultiplayer();
    }

    UIElement MultiplayerPage()
    {
        StartServerTimers();
        var root = new Grid();
        foreach (var height in new[] {GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), new GridLength(178), GridLength.Auto})
            root.RowDefinitions.Add(new RowDefinition {Height = height});
        Place(root, MpHeader(), row: 0);
        var tools = new StackPanel();
        tools.Children.Add(MpToolbar());
        Place(root, tools, row: 1);

        var middle = Columns(-1, 12, 270);
        Place(middle, ServerTable(), 0);
        var side = new Grid();
        side.RowDefinitions.Add(new RowDefinition {Height = new GridLength(2, GridUnitType.Star)});
        side.RowDefinitions.Add(new RowDefinition {Height = new GridLength(10)});
        side.RowDefinitions.Add(new RowDefinition {Height = new GridLength(3, GridUnitType.Star)});
        Place(side, PlayersCard(), row: 0);
        Place(side, ChatCard(), row: 2);
        Place(middle, side, 2);
        Place(root, middle, row: 2);

        var bottom = Columns(-1, 12, 270); // the same columns as above: the edges line up
        bottom.Margin = new Thickness(0, 10, 0, 0);
        var about = Columns(-1, 10, -1);
        Place(about, InfoCard(), 0);
        Place(about, GraphCard(), 2);
        Place(bottom, about, 0);
        Place(bottom, ConnectCard(), 2);
        Place(root, bottom, row: 3);

        var status = new DockPanel {Margin = new Thickness(2, 8, 2, 0)};
        statusRight = Cell("", 11, MpDim); DockPanel.SetDock(statusRight, Dock.Right); status.Children.Add(statusRight);
        statusLeft = Cell("", 11, MpMuted); status.Children.Add(statusLeft);
        Place(root, status, row: 4);

        multiplayerRoot = root;
        FitMultiplayer();
        FillServers(); FillSelected(); RenderChat();
        Dispatcher.BeginInvoke(async () => await RunAsync(async () => {
            if (servers.Count == 0) await RefreshServers();
        }));
        return root;
    }
    // Страница занимает всю высоту окна; в маленьком окне появляется прокрутка.
    void FitMultiplayer()
    {
        if (multiplayerRoot != null && PageViewport.ActualHeight > 0) multiplayerRoot.Height = Math.Max(560, PageViewport.ActualHeight - 22);
    }

    UIElement MpHeader()
    {
        var header = new DockPanel();
        var nickPanel = new StackPanel {Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center};
        var caption = Cell(T("NICK"), 11, MpMuted, true); caption.Margin = new Thickness(0, 0, 9, 0); nickPanel.Children.Add(caption);
        var (frame, box) = MpField(T("Your nickname"), store.Data.Nick, 24);
        frame.Width = 150;
        void SaveNick()
        {
            var value = box.Text.Trim();
            if (value != "" && Validation.NeedsNick(value)) {Toast(T(Validation.OwnNick)); return;}
            if (value == store.Data.Nick || value == "") return;
            Run(() => {Validation.Nick(value); store.Data.Nick = value; store.Save();});
        }
        box.TextChanged += (_, _) => {
            var typed = box.Text.Trim();
            try {store.Data.Nick = Validation.NeedsNick(typed) ? "" : Validation.Nick(typed); store.Save();}
            catch (InvalidDataException) {} // too long: the last good one stays
            UpdatePlay();
        };
        box.LostFocus += (_, _) => SaveNick();
        box.KeyDown += (_, e) => {if (e.Key == Key.Enter) {SaveNick(); e.Handled = true;}};
        nickPanel.Children.Add(frame);
        DockPanel.SetDock(nickPanel, Dock.Right); header.Children.Add(nickPanel);
        header.Children.Add(TopTabs());
        header.Margin = new Thickness(0, 0, 0, 8);
        return new StackPanel {Children = {header, RayLine()}, Margin = new Thickness(0, 0, 0, 8)};
    }

    // The sunset line under the tabs; now and then a glint runs along it from left to right.
    UIElement RayLine()
    {
        var line = new Grid {Height = 6, ClipToBounds = true};
        line.Children.Add(new Border {Height = 2, Background = Sunset(), VerticalAlignment = VerticalAlignment.Center});
        if (!store.Data.Settings.Animations) return line;
        const double length = 190;
        var light = new LinearGradientBrush {StartPoint = new Point(0, 0), EndPoint = new Point(1, 0)};
        light.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0));
        light.GradientStops.Add(new GradientStop(Color.FromArgb(110, 255, 214, 232), .6));
        light.GradientStops.Add(new GradientStop(Colors.White, .9));
        light.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));
        var move = new TranslateTransform(-length, 0);
        var ray = new Border {Width = length, Height = 3, CornerRadius = new CornerRadius(1.5), Background = light, RenderTransform = move,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
            Effect = new System.Windows.Media.Effects.DropShadowEffect {Color = (Color)ColorConverter.ConvertFromString("#FF7EB3"), BlurRadius = 9, ShadowDepth = 0, Opacity = .9}};
        line.Children.Add(ray);
        line.SizeChanged += (_, e) => {
            if (!e.WidthChanged) return;
            var run = new DoubleAnimationUsingKeyFrames {RepeatBehavior = RepeatBehavior.Forever, Duration = TimeSpan.FromSeconds(18)};
            run.KeyFrames.Add(new DiscreteDoubleKeyFrame(-length, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            run.KeyFrames.Add(new LinearDoubleKeyFrame(-length, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2))));
            run.KeyFrames.Add(new SplineDoubleKeyFrame(e.NewSize.Width, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(7)), new KeySpline(.4, 0, .6, 1)));
            move.BeginAnimation(TranslateTransform.XProperty, run);
        };
        return line;
    }

    UIElement MpToolbar()
    {
        var bar = new DockPanel {Margin = new Thickness(0, 0, 0, 10)};
        Button TabButton(string glyph, string label, bool internet)
        {
            var button = MpButton(label, () => {internetTab = internet; Render(); if (internet && internetServers.Count == 0) _ = RunAsync(LoadInternet);}, glyph);
            var active = internetTab == internet;
            button.Background = C(active ? "#3F1E4C" : "#00000000"); button.BorderBrush = C(active ? MpPink : "#00000000"); button.Foreground = C(active ? MpText : MpMuted);
            button.Margin = new Thickness(0, 0, 6, 0); button.FontWeight = FontWeights.SemiBold;
            return button;
        }
        var tabs = new StackPanel {Orientation = Orientation.Horizontal};
        tabs.Children.Add(TabButton("", T("Internet"), true));
        tabs.Children.Add(TabButton("", T("Favorites"), false));
        DockPanel.SetDock(tabs, Dock.Left); bar.Children.Add(tabs);

        var add = MpButton(T("Add"), AddServerDialog, ""); add.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(add, Dock.Right); bar.Children.Add(add);
        CheckBox Filter(string label, bool value, Action<bool> set)
        {
            var box = new CheckBox {Content = label, IsChecked = value, Foreground = C(MpText), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 12};
            box.Click += (_, _) => {set(box.IsChecked == true); FillServers();};
            DockPanel.SetDock(box, Dock.Right); return box;
        }
        bar.Children.Add(Filter(T("Online"), onlyOnline, value => onlyOnline = value));
        bar.Children.Add(Filter(T("Not empty"), onlyPlayers, value => onlyPlayers = value));
        var (modeFrame, modeBox) = MpField(T("Mode"), modeFilter, 40);
        modeFrame.Width = 90; modeFrame.Margin = new Thickness(8, 0, 0, 0);
        modeBox.TextChanged += (_, _) => {modeFilter = modeBox.Text; FillServers();};
        DockPanel.SetDock(modeFrame, Dock.Right); bar.Children.Add(modeFrame);
        var (searchFrame, searchBox) = MpField(T("Search by name or address"), serverSearch);
        searchFrame.Margin = new Thickness(6, 0, 0, 0);
        searchBox.TextChanged += (_, _) => {serverSearch = searchBox.Text; FillServers();};
        bar.Children.Add(searchFrame);
        return bar;
    }

    // Точка, название, игроки, боты, пинг, режим, язык и место под кнопку.
    static Grid TableColumns() => Columns(28, -0.9, 64, 48, 58, -0.8, 58, 34);
    UIElement ServerTable()
    {
        var table = new DockPanel();
        var head = TableColumns(); head.Margin = new Thickness(11, 12, 8, 9);
        var names = new[] {T("SERVER"), T("PLAYERS"), T("BOTS"), T("PING"), T("MODE"), T("LANG")};
        for (var i = 0; i < names.Length; i++) Place(head, Cell(names[i], 10, MpMuted, true), i + 1);
        var icon = Glyph("\uE72C", 15, C(MpText));
        refreshSpin = new RotateTransform(); icon.RenderTransform = refreshSpin; icon.RenderTransformOrigin = new Point(.5, .5);
        var refresh = Button("", () => _ = RunAsync(() => RefreshList()));
        refresh.Content = icon; refresh.ToolTip = T("Refresh server list"); refresh.Width = 30; refresh.Height = 28; refresh.Padding = new Thickness(0);
        refresh.Background = Brushes.Transparent; refresh.BorderThickness = new Thickness(0);
        refresh.HorizontalAlignment = HorizontalAlignment.Right; refresh.Margin = new Thickness(0, 0, 8, 0);
        System.Windows.Automation.AutomationProperties.SetName(refresh, "server-refresh");
        var top = new Grid(); top.Children.Add(head); top.Children.Add(refresh);
        var line = new Border {Child = top, BorderBrush = C(MpBorder), BorderThickness = new Thickness(0, 0, 0, 1)};
        DockPanel.SetDock(line, Dock.Top); table.Children.Add(line);

        var words = Text(T("Searching for servers…"), 12, MpPink, true); words.HorizontalAlignment = HorizontalAlignment.Center; words.Margin = new Thickness(0, 9, 0, 8);
        var bar = new ProgressBar {IsIndeterminate = true, Height = 2, BorderThickness = new Thickness(0), Background = C(MpBorder), Foreground = Sunset()};
        searchBanner = new Border {Child = Vertical(words, bar), Visibility = Visibility.Collapsed};
        DockPanel.SetDock(searchBanner, Dock.Top); table.Children.Add(searchBanner);
        serverRows = new StackPanel {Margin = new Thickness(0, 4, 0, 4)};
        table.Children.Add(Scroll(serverRows));
        ShowSearching();
        return Panel(table, new Thickness(0));
    }
    Border? searchBanner;
    RotateTransform? refreshSpin;
    bool searching, quietSearch;
    DispatcherTimer? listTimer;

    // Once a minute, while the list is on screen. Quiet: no banner that would push the rows down.
    void StartListRefresh()
    {
        listTimer = new DispatcherTimer {Interval = TimeSpan.FromMinutes(1)};
        listTimer.Tick += (_, _) => {if (page == 2 && WindowState != WindowState.Minimized) _ = RunAsync(() => RefreshList(true));};
        listTimer.Start();
    }

    // Looks for servers and keeps it visible long enough to be noticed, even when the answer comes at once.
    async Task RefreshList(bool quiet = false)
    {
        if (searching) return;
        searching = true; quietSearch = quiet; ShowSearching();
        try {
            var seen = Task.Delay(quiet ? 900 : 1500);
            if (internetTab) await LoadInternet(); else await RefreshServers();
            await seen;
        }
        finally {searching = false; ShowSearching(); FillServers();}
    }

    void ShowSearching()
    {
        if (searchBanner != null) searchBanner.Visibility = searching && !quietSearch ? Visibility.Visible : Visibility.Collapsed;
        refreshSpin?.BeginAnimation(RotateTransform.AngleProperty, searching ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(.9)) {RepeatBehavior = RepeatBehavior.Forever} : null);
    }

    void FillServers()
    {
        if (serverRows == null) return;
        serverRows.Children.Clear();
        var search = serverSearch.Trim();
        string? first = null;
        foreach (var address in ShownList()) {
            var info = Info(address);
            var name = info == null || info.Name == "" ? address : info.Name;
            if (search != "" && !name.Contains(search, StringComparison.OrdinalIgnoreCase) && !address.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            if (modeFilter.Trim() != "" && !(info?.Online == true ? "freeroam" : "").Contains(modeFilter.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (onlyOnline && info?.Online != true || onlyPlayers && !(info != null && Humans(info) > 0)) continue;
            first ??= address;
            var selected = address == selectedServer;
            var online = info?.Online == true;
            var row = TableColumns(); row.Margin = new Thickness(8, 9, 8, 9);
            Place(row, new Ellipse {Width = 8, Height = 8, Fill = C(info == null ? MpDim : online ? MpGreen : MpRed), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(6, 0, 0, 0)}, 0);
            var label = new DockPanel();
            if (HasPassword(address)) {
                var padlock = new TextBlock {Text = "\uE72E", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, Foreground = C(MpYellow),
                    Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = T("Password required")};
                DockPanel.SetDock(padlock, Dock.Left); label.Children.Add(padlock);
            }
            label.Children.Add(Cell(name));
            Place(row, label, 1);
            Place(row, Cell(online ? PlayerText(info!) : "—", 12, MpMuted), 2);
            var bots = online ? Bots(address) : "";
            Place(row, Cell(bots == "" ? "—" : bots, 12, MpMuted), 3);
            Place(row, Cell(online ? info!.Ping + T(" ms") : "—", 12, online ? PingColor(info!.Ping) : MpDim), 4);
            Place(row, Cell(online ? "freeroam" : info == null ? "…" : T("offline"), 12, MpMuted), 5);
            Place(row, Cell(online ? "ENG" : "", 12, MpMuted), 6);
            var button = Button("", () => {selectFirst = false; _ = RunAsync(() => SelectServer(address));});
            button.Content = row; button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(0); button.Background = C(selected ? MpSelect : "#00000000");
            button.BorderBrush = C(selected ? MpPink : "#00000000"); button.BorderThickness = new Thickness(3, 0, 0, 0);
            // Кнопка лежит поверх строки, а не внутри неё: иначе нажатие на значок заодно выбирало бы сервер.
            var favorite = store.Data.Servers.Contains(address);
            var mark = Button("", () => ToggleFavorite(address));
            mark.Content = Glyphed(!internetTab ? "\uE74D" : favorite ? "\uE735" : "\uE734", "");
            mark.ToolTip = favorite ? T("Remove from favorites") : T("Add to favorites");
            mark.Background = Brushes.Transparent; mark.BorderThickness = new Thickness(0); mark.Foreground = C(MpText);
            mark.Width = 30; mark.Height = 28; mark.Padding = new Thickness(0); mark.Margin = new Thickness(0, 0, 8, 0);
            mark.HorizontalAlignment = HorizontalAlignment.Right; mark.VerticalAlignment = VerticalAlignment.Center;
            System.Windows.Automation.AutomationProperties.SetName(mark, "server-favorite");
            var line = new Grid(); line.Children.Add(button); line.Children.Add(mark);
            line.MouseRightButtonUp += (_, e) => {e.Handled = true; ServerMenu(address);};
            serverRows.Children.Add(line);
        }
        if (serverRows.Children.Count == 0) {
            var empty = Note(internetTab && internetLoading ? T("Searching for servers…")
                : internetTab && internetFailed ? T("The public server list is unavailable. You can add a server with the Add button.")
                : ShownList().Any() ? T("Nothing matches the filters.")
                : internetTab ? T("The list is empty. Press refresh.") : T("Press Add to enter a server address."));
            empty.Margin = new Thickness(16, 12, 16, 12); serverRows.Children.Add(empty);
        }
        FillStatus();
        // Только что открыли вкладку: выбираем первый сервер списка, как только он появился.
        if (selectFirst && first != null) {
            selectFirst = false;
            var address = first;
            Dispatcher.BeginInvoke(() => _ = RunAsync(() => SelectServer(address)));
        }
    }
    // Живые игроки: боты в это число не входят.
    int Humans(ServerInfo info) => Math.Max(0, info.Players - (int.TryParse(Bots(info.Address), out var bots) ? bots : 0));
    string PlayerText(ServerInfo info) => info.MaxPlayers > 0 ? $"{Humans(info)}/{info.MaxPlayers}" : Humans(info).ToString();
    static string PingColor(int ping) => ping < 80 ? MpGreen : ping < 160 ? MpYellow : MpRed;
    // Right click on a server. The menu belongs to the window: the rows are rebuilt while it is open.
    void ServerMenu(string address)
    {
        var info = Info(address);
        var name = info == null || info.Name == "" ? address : info.Name;
        var menu = new ContextMenu {PlacementTarget = this, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint};
        void Item(string glyph, string label, Action action)
        {
            var item = new MenuItem {Header = label, Icon = Glyph(glyph, 13, C(MpPink))};
            item.Click += (_, _) => Run(action); menu.Items.Add(item);
        }
        void Copy(string text) {Clipboard.SetText(text); Toast(T("Copied."));}
        Item("\uE768", T("Play"), () => _ = RunAsync(async () => {selectFirst = false; await SelectServer(address); await Connect();}));
        var favorite = store.Data.Servers.Contains(address);
        Item(favorite ? "\uE735" : "\uE734", favorite ? T("Remove from favorites") : T("Add to favorites"), () => ToggleFavorite(address));
        menu.Items.Add(new Separator());
        Item("\uE8C8", T("Copy address"), () => Copy(address));
        Item("\uE8AC", T("Copy name"), () => Copy(name));
        Item("\uE946", T("Copy server info"), () => Copy($"{name}\n{address}" + (info?.Online == true ? $"\n{T("Players")}: {PlayerText(info)}, {info.Ping} ms" : "")));
        menu.Items.Add(new Separator());
        Item("\uE72C", T("Refresh server list"), () => _ = RunAsync(() => RefreshList()));
        menu.IsOpen = true;
    }

    // Text the player can select with the mouse and copy.
    static TextBox Selectable(string value, double size, string color, bool bold = false) => new() {
        Text = value, IsReadOnly = true, FontSize = size, Foreground = C(color), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), IsTabStop = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(-2, 0, 0, 0)};

    void FillStatus()
    {
        if (statusLeft == null || statusRight == null) return;
        var shown = ShownList().ToList();
        var answered = shown.Select(Info).Where(x => x?.Online == true).ToList();
        statusLeft.Text = T($"Servers: {shown.Count}   ·   online: {answered.Count}   ·   players: {answered.Sum(x => Humans(x!))}");
        statusRight.Text = T($"favorites: {store.Data.Servers.Count}");
    }

    UIElement PlayersCard()
    {
        var card = new DockPanel();
        var head = new DockPanel {Margin = new Thickness(0, 0, 0, 6)};
        playerCount = Cell("", 14, MpText, true); DockPanel.SetDock(playerCount, Dock.Right); head.Children.Add(playerCount);
        head.Children.Add(Cell(T("PLAYERS ONLINE"), 10, MpMuted, true));
        DockPanel.SetDock(head, Dock.Top); card.Children.Add(head);
        playerRows = new StackPanel();
        card.Children.Add(Scroll(playerRows));
        return Panel(card, new Thickness(13, 10, 13, 8));
    }
    UIElement ChatCard()
    {
        var card = new DockPanel();
        var head = new DockPanel {Margin = new Thickness(0, 0, 0, 7)};
        chatStatus = Cell(lobbyActive ? T("Connecting…") : T("Not connected"), 10, MpMuted);
        DockPanel.SetDock(chatStatus, Dock.Right); head.Children.Add(chatStatus);
        head.Children.Add(Cell(T("SERVER CHAT"), 10, MpMuted, true));
        DockPanel.SetDock(head, Dock.Top); card.Children.Add(head);
        chatLines = new StackPanel();
        chatScroll = Scroll(chatLines);
        card.Children.Add(chatScroll);
        return Panel(card, new Thickness(13, 10, 13, 12));
    }
    UIElement InfoCard()
    {
        infoRows = new StackPanel();
        return Panel(Scroll(infoRows), new Thickness(15, 12, 15, 10));
    }
    UIElement GraphCard()
    {
        var card = new DockPanel();
        var head = new DockPanel {Margin = new Thickness(0, 0, 0, 10)};
        pingLabel = Cell("", 13, MpGreen, true); DockPanel.SetDock(pingLabel, Dock.Right); head.Children.Add(pingLabel);
        head.Children.Add(Cell(T("PING"), 10, MpMuted, true));
        DockPanel.SetDock(head, Dock.Top); card.Children.Add(head);
        pingGraph = new Canvas {ClipToBounds = false};
        pingGraph.SizeChanged += (_, _) => DrawPing();
        card.Children.Add(pingGraph);
        return Panel(card, new Thickness(15, 12, 15, 14));
    }
    // A card with two soft lights that drift very slowly behind its content; still when animations are off.
    Border Glowing(UIElement child, Thickness padding)
    {
        var layers = new Grid();
        void Light(string color, Point from, Point to, double seconds)
        {
            var tint = (Color)ColorConverter.ConvertFromString(color);
            var brush = new RadialGradientBrush {Center = from, GradientOrigin = from, RadiusX = .75, RadiusY = .7};
            brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(Theme.Light ? 0x40 : 0x34), tint.R, tint.G, tint.B), 0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, tint.R, tint.G, tint.B), 1));
            layers.Children.Add(new Border {Background = brush, CornerRadius = new CornerRadius(10), IsHitTestVisible = false});
            if (!store.Data.Settings.Animations) return;
            var drift = new PointAnimation(from, to, TimeSpan.FromSeconds(seconds)) {AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase {EasingMode = EasingMode.EaseInOut}};
            Timeline.SetDesiredFrameRate(drift, 30);
            brush.BeginAnimation(RadialGradientBrush.CenterProperty, drift);
            brush.BeginAnimation(RadialGradientBrush.GradientOriginProperty, drift);
        }
        Light("#FF3E8C", new Point(0, .1), new Point(1, .55), 9);
        Light("#7C5CFF", new Point(1, .95), new Point(.1, .7), 13);
        var content = new Border {Child = child, Padding = padding};
        layers.Children.Add(content);
        var card = Panel(layers, new Thickness(0));
        return card;
    }

    // The PLAY button "breathes": the glow behind it swells, inviting a click.
    // It rests while there is nothing to join, and stays still when animations are off.
    void Breathe(Border halo, Button button)
    {
        var glow = new System.Windows.Media.Effects.DropShadowEffect {Color = (Color)ColorConverter.ConvertFromString("#FF4F7E"), ShadowDepth = 0, BlurRadius = 12, Opacity = .3};
        halo.Effect = glow; // on a layer of its own: an effect on the button would blur its text
        var scale = new ScaleTransform(1, 1);
        halo.RenderTransform = scale; halo.RenderTransformOrigin = new Point(.5, .5); // never the button: its letters would jitter
        void Set()
        {
            var alive = button.IsEnabled && store.Data.Settings.Animations;
            halo.Visibility = button.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            DoubleAnimation? Wave(double from, double to) {
                if (!alive) return null;
                var wave = new DoubleAnimation(from, to, TimeSpan.FromSeconds(3.5)) {AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase {EasingMode = EasingMode.EaseInOut}};
                Timeline.SetDesiredFrameRate(wave, 30);
                return wave;
            }
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Wave(1, 1.008));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Wave(1, 1.03));
            glow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, Wave(10, 17));
            glow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, Wave(.2, .45));
        }
        button.IsEnabledChanged += (_, _) => Set();
        Set();
    }

    TextBlock? playWords;

    // PLAY works only with a server selected and a nickname of the player's own; otherwise it says what is missing.
    void UpdatePlay()
    {
        if (playButton == null) return;
        var named = !Validation.NeedsNick(store.Data.Nick);
        playButton.IsEnabled = selectedServer != "" && named;
        if (playWords != null) playWords.Text = named ? T("PLAY") : T("ENTER YOUR NICK FIRST");
    }

    UIElement ConnectCard()
    {
        var card = new DockPanel();
        var caption = Cell(T("CONNECTION"), 10, MpMuted, true); caption.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(caption, Dock.Top); card.Children.Add(caption);
        copyButton = MpButton(T("Address"), () => {if (selectedServer == "") return; Clipboard.SetText(selectedServer); Toast(T("Address copied."));}, "");
        DockPanel.SetDock(copyButton, Dock.Bottom); card.Children.Add(copyButton);
        playButton = Button("", () => _ = RunAsync(Connect));
        var label = Glyphed("", T("PLAY"));
        playWords = ((System.Windows.Controls.Panel)label).Children.OfType<TextBlock>().LastOrDefault();
        playButton.Content = label; playButton.Background = Sunset(); playButton.Foreground = Brushes.White; playButton.BorderThickness = new Thickness(0);
        playButton.FontSize = 16; playButton.FontWeight = FontWeights.Bold;
        playButton.HorizontalAlignment = HorizontalAlignment.Stretch; playButton.VerticalAlignment = VerticalAlignment.Stretch;
        if (store.Data.Launchers.FirstOrDefault(x => x.Id == store.Data.Selected) is {} chosen) playButton.ToolTip = T($"Starts with {chosen.Name}");
        var play = new Grid {Margin = new Thickness(0, 0, 0, 8)};
        var halo = new Border {CornerRadius = new CornerRadius(8), Background = Sunset(), IsHitTestVisible = false};
        play.Children.Add(halo);
        play.Children.Add(playButton);
        Breathe(halo, playButton);
        UpdatePlay();
        card.Children.Add(play);
        return Glowing(card, new Thickness(15, 12, 15, 12));
    }

    // Всё, что зависит от выбранного сервера: игроки, сведения, график и кнопки.
    void FillSelected()
    {
        var info = Info(selectedServer);
        var has = selectedServer != "";
        var details = serverDetails.TryGetValue(selectedServer, out var found) ? found : default;
        var loaded = details.ValueKind == JsonValueKind.Object && details.TryGetProperty("players", out _);
        if (playerCount != null) playerCount.Text = info?.Online == true ? PlayerText(info) : "";
        if (playerRows != null) {
            playerRows.Children.Clear();
            if (loaded) {
                var pings = serverPings.TryGetValue(selectedServer, out var known) ? known.ToList() : [];
                foreach (var player in details.GetProperty("players").EnumerateArray()) {
                    var row = new DockPanel {Margin = new Thickness(0, 4, 0, 4)};
                    var seconds = player.TryGetProperty("seconds", out var value) ? value.GetDouble() : 0;
                    var time = Cell(seconds >= 3600 ? T($"{(int)(seconds / 3600)} h") : T($"{(int)(seconds / 60)} min"), 11, MpMuted);
                    DockPanel.SetDock(time, Dock.Right); row.Children.Add(time);
                    var nick = player.GetProperty("nick").GetString() ?? "?";
                    // Одинаковые ники идут в обоих списках в одном порядке: берём первый и убираем его.
                    var at = pings.FindIndex(x => x.Nick == nick);
                    var ping = at < 0 ? -1 : pings[at].Ping;
                    if (at >= 0) pings.RemoveAt(at);
                    var delay = Cell(ping < 0 ? "—" : ping + T(" ms"), 11, ping < 0 ? MpDim : PingColor(ping));
                    delay.Width = 56; delay.TextAlignment = TextAlignment.Right; delay.Margin = new Thickness(0, 0, 14, 0);
                    DockPanel.SetDock(delay, Dock.Right); row.Children.Add(delay);
                    row.Children.Add(Cell(nick));
                    playerRows.Children.Add(row);
                }
            }
            if (playerRows.Children.Count == 0) playerRows.Children.Add(Cell(!has ? T("Select a server") : T("No visible players"), 11, MpDim));
        }
        // Only what the card really shows: the server's uptime changes every time and would drop the selection.
        var facts = loaded && details.TryGetProperty("rules", out var shownRules)
            ? string.Join(",", shownRules.EnumerateArray().Where(x => x.GetProperty("key").GetString() is "bots" or "session_size").Select(x => x.GetProperty("value").GetString())) : "";
        var shown = string.Join("|", selectedServer, info?.Name, info?.Online, info?.Online == true ? PlayerText(info) : "", facts, Theme.Light);
        if (infoRows != null && infoRows.Tag as string != shown) {
            infoRows.Tag = shown;
            infoRows.Children.Clear();
            infoRows.Children.Add(Cell(T("SERVER"), 10, MpMuted, true));
            var name = Selectable(!has ? T("None selected") : info == null || info.Name == "" ? selectedServer : info.Name, 15, MpText, true);
            name.Margin = new Thickness(-2, 7, 0, 7); infoRows.Children.Add(name);
            void Line(string key, string value)
            {
                var row = Columns(70, -1); row.Margin = new Thickness(0, 2, 0, 2);
                Place(row, Cell(key, 11, MpMuted), 0); var text = Selectable(value, 11, MpText); text.ToolTip = value; Place(row, text, 1);
                infoRows.Children.Add(row);
            }
            string Rule(string key) => loaded && details.TryGetProperty("rules", out var rules)
                ? rules.EnumerateArray().Where(x => x.GetProperty("key").GetString() == key).Select(x => x.GetProperty("value").GetString() ?? "").FirstOrDefault() ?? "" : "";
            if (has) {
                Line(T("Address"), selectedServer);
                if (info?.Online == true) {
                    var bots = Rule("bots");
                    Line(T("Players"), PlayerText(info) + (bots == "" ? "" : T("  ·  bots: ") + bots));
                    var size = Rule("session_size");
                    if (size != "") Line(T("Slots"), T("up to " + size + " per session"));
                    Line(T("Mode"), "freeroam");
                    Line(T("Language"), "ENG");
                } else Line(T("Status"), info == null ? T("Checking…") : T("Server is not responding"));
            }
        }
        UpdatePlay();
        if (copyButton != null) copyButton.IsEnabled = has;
        DrawPing();
    }
    void DrawPing()
    {
        if (pingGraph == null || pingLabel == null) return;
        pingGraph.Children.Clear();
        var history = pingHistory.TryGetValue(selectedServer, out var found) ? found : [];
        var info = Info(selectedServer);
        pingLabel.Text = info?.Online == true ? info.Ping + T(" ms") : "";
        pingLabel.Foreground = C(PingColor(info?.Ping ?? 0));
        double width = pingGraph.ActualWidth, height = pingGraph.ActualHeight;
        if (width < 60 || height < 40) return;
        var top = Math.Max(100, (history.DefaultIfEmpty(0).Max() + 49) / 50 * 50);
        const double left = 30;
        for (var i = 0; i <= 4; i++) {
            var y = height - 6 - (height - 12) * i / 4;
            pingGraph.Children.Add(new Line {X1 = left, X2 = width, Y1 = y, Y2 = y, Stroke = C(i == 0 ? MpBorder : "#20233C"), StrokeThickness = 1});
            var label = new TextBlock {Text = (top * i / 4).ToString(), FontSize = 9, Foreground = C(MpDim), Width = left - 7, TextAlignment = TextAlignment.Right};
            Canvas.SetTop(label, y - 7); pingGraph.Children.Add(label);
        }
        if (history.Count == 0) return;
        var step = (width - left - 6) / 39;
        var points = new PointCollection(history.Select((ping, i) => new Point(width - 5 - (history.Count - 1 - i) * step, height - 6 - (height - 12) * ping / top)));
        pingGraph.Children.Add(new Polyline {Points = points, Stroke = Sunset(), StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round});
        var dot = new Ellipse {Width = 8, Height = 8, Fill = C("#FF9C3C")};
        Canvas.SetLeft(dot, points[^1].X - 4); Canvas.SetTop(dot, points[^1].Y - 4); pingGraph.Children.Add(dot);
    }

    void Remember(ServerInfo info)
    {
        servers.RemoveAll(x => x.Address == info.Address); servers.Add(info);
        if (!info.Online) return;
        if (!pingHistory.TryGetValue(info.Address, out var history)) pingHistory[info.Address] = history = [];
        history.Add(Math.Max(0, info.Ping));
        if (history.Count > 40) history.RemoveAt(0);
    }
    async Task SelectServer(string address)
    {
        if (selectedServer != address || !lobbyActive) {
            selectedServer = address; messages.Clear(); firstHistory = 0;
            FillServers(); FillSelected(); RenderChat();
            NativeNetwork.Start(address); lobbyActive = true; chatTimer.Start();
        }
        Remember(await NativeNetwork.Query(address));
        await UpdateDetails(address);
    }
    async Task RefreshServers()
    {
        if (refreshing) return; refreshing = true;
        try {
            var found = await Task.WhenAll(ShownList().ToList().Select(NativeNetwork.Query));
            foreach (var info in found) Remember(info);
            // Правила нужны всему списку: по ним рисуется замок у серверов с паролем.
            await Task.WhenAll(found.Where(x => x.Online).Select(async x => {
                try {serverDetails[x.Address] = await NativeNetwork.Details(x.Address);}
                catch (IOException) {serverDetails.Remove(x.Address);}
            }));
        }
        finally {refreshing = false;}
        if (page != 2) return;
        FillServers(); FillSelected();
        if (selectedServer != "") await UpdateDetails(selectedServer);
    }
    async Task PingSelected()
    {
        var address = selectedServer;
        if (!ShowsServer || address == "" || pinging || WindowState == WindowState.Minimized) return;
        pinging = true;
        try {Remember(await NativeNetwork.Query(address)); await UpdateDetails(address);}
        catch (Exception error) {pingTimer.Stop(); Log(error.Message); Toast(error.Message);}
        finally {pinging = false;}
    }
    async Task UpdateDetails(string address)
    {
        var pings = ServerDirectory.Pings(address);
        try {serverDetails[address] = await NativeNetwork.Details(address);}
        catch (IOException) {serverDetails.Remove(address);}
        serverPings[address] = await pings;
        if (!ShowsServer) return;
        FillServers(); FillSelected();
    }
    // Вкладка «Интернет»: мастер-сервер и все серверы, которые у него отметились.
    async Task LoadInternet()
    {
        if (internetLoading) return;
        internetLoading = true; internetFailed = false; FillServers();
        var found = new List<string> {ServerDirectory.Address};
        try {found.AddRange(await ServerDirectory.Load());}
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException) {
            internetFailed = true;
            Log(T("The public server list is unavailable: ") + error.Message);
        } finally {internetLoading = false;}
        // Свой сервер по внешнему адресу с этого же компьютера обычно не открывается: показываем его по местному.
        if (localServer.Running) {found.Remove(localServer.PublicAddress); found.Add("127.0.0.1:" + localServer.Port);}
        if (internetFailed) found.AddRange(internetServers); // keep what is already listed
        internetServers = found.Distinct().ToList();
        FillServers();
        await RefreshServers();
    }

    void AddServerDialog() => Dialog(T("Add server"), (body, dialog, save) => {
        var address = Field(body, T("Address · host:port"));
        save.Click += (_, _) => Run(() => {
            var text = address.Text.Trim(); Validation.Address(text);
            if (!store.Data.Servers.Contains(text)) store.Data.Servers.Add(text);
            store.Save(); internetTab = false; dialog.Close(); Render(); _ = RunAsync(async () => {await SelectServer(text); await RefreshServers();});
        });
    });
    // Сколько ботов на сервере; "" — сервер старой версии этого не сообщает.
    string Bots(string address) => serverDetails.TryGetValue(address, out var details) && details.TryGetProperty("rules", out var rules)
        ? rules.EnumerateArray().Where(x => x.GetProperty("key").GetString() == "bots").Select(x => x.GetProperty("value").GetString() ?? "").FirstOrDefault() ?? "" : "";
    bool HasPassword(string address) => serverDetails.TryGetValue(address, out var details) && details.TryGetProperty("rules", out var rules)
        && rules.EnumerateArray().Any(x => x.GetProperty("key").GetString() == "password" && x.GetProperty("value").GetString() == "1");
    // null — игрок передумал.
    string? AskPassword()
    {
        string? result = null;
        Dialog(T("Password required"), (body, dialog, save) => {
            var field = Field(body, T("Enter the 6-digit password"));
            field.MaxLength = 6; save.IsDefault = true;
            dialog.ContentRendered += (_, _) => field.Focus();
            save.Click += (_, _) => Run(() => {
                if (!ServerPassword.Valid(field.Text.Trim())) throw new InvalidDataException(T("The password is exactly 6 digits."));
                result = field.Text.Trim(); dialog.Close();
            });
        }, T("Join"));
        return result;
    }

    // null — игрок передумал.
    string? AskNick()
    {
        string? result = null;
        Dialog(T("Your nickname"), (body, dialog, save) => {
            var field = Field(body, T("Other players will see it"));
            field.MaxLength = 24; save.IsDefault = true;
            dialog.ContentRendered += (_, _) => {field.Focus(); field.SelectAll();};
            save.Click += (_, _) => Run(() => {
                if (Validation.NeedsNick(field.Text)) throw new InvalidDataException(T(Validation.OwnNick));
                result = Validation.Nick(field.Text); dialog.Close();});
        }, T("Play"));
        return result;
    }

    void ToggleFavorite(string address)
    {
        if (store.Data.Servers.Remove(address)) {
            if (!internetTab && address == selectedServer) {
                selectedServer = ""; messages.Clear();
                if (lobbyActive) {NativeNetwork.lx_lobby_stop(); lobbyActive = false; chatTimer.Stop();}
            }
        } else store.Data.Servers.Add(address);
        store.Save(); Render();
    }

    // Все игроки сервера — в одной общей игре: номер и пароль общие, вводить их не нужно.
    // Compared with the list the server has just sent; without a list nobody is turned away.
    bool NickTaken(string address, string nick) =>
        serverDetails.TryGetValue(address, out var details) && details.ValueKind == JsonValueKind.Object
        && details.TryGetProperty("players", out var players)
        && players.EnumerateArray().Any(x => string.Equals(x.GetProperty("nick").GetString()?.Trim(), nick.Trim(), StringComparison.OrdinalIgnoreCase));

    async Task Connect()
    {
        const uint number = 100000;
        var password = "LeoniX public server game";
        var address = selectedServer;
        if (address == "") throw new InvalidOperationException(T("Select a server."));
        if (!store.Data.Launchers.Any(x => x.Id == store.Data.Selected)) {LauncherDialog(); return;}
        // Снятую галочку «Мультиплеер» лаунчер сам не ставит: игра запускается без него, с остальными модами и картой.
        if (Multiplayer() is {Enabled: false}) {
            WriteVoiceFiles();
            if (launch.Start(false)) {
                Toast(T("Game launched without multiplayer: it is off in Mods."));
                if (store.Data.Settings.MinimizeOnLaunch) WindowState = WindowState.Minimized;
            }
            return;
        }
        if (!EnsureMultiplayer()) return;
        if (Validation.NeedsNick(store.Data.Nick)) {
            var nick = AskNick();
            if (nick == null) return;
            store.Data.Nick = nick; store.Save(); Render();
        }
        if (playButton != null) playButton.IsEnabled = false;
        try {
            await UpdateDetails(address);
            if (NickTaken(address, store.Data.Nick))
                throw new InvalidOperationException(T($"Someone on this server already uses the nickname {store.Data.Nick}. Change it in the NICK field. If you have just left the server, wait a few seconds."));
            if (HasPassword(address)) {
                // Пароль спрашиваем один раз; дальше он сам уходит в игру. Сменили на сервере — спросим снова.
                var code = localServer.Running && address == "127.0.0.1:" + localServer.Port ? localServer.Password : store.Data.ServerPasswords.GetValueOrDefault(address);
                if (code != null && !await ServerPassword.Check(address, code)) {store.Data.ServerPasswords.Remove(address); store.Save(); code = null;}
                if (code == null) {
                    code = AskPassword();
                    if (code == null) return;
                    if (!await ServerPassword.Check(address, code)) throw new InvalidOperationException(T("Wrong password."));
                }
                store.Data.ServerPasswords[address] = code; store.Save();
                password = code;
            }
            // Со своим мультиплеером из «Модов» грузятся все включённые моды; обмен модами нужен только встроенному.
            PreparedMods? sessionMods = null;
            if (!store.Data.Mods.Any(x => x.Enabled && LaunchService.IsMultiplayer(x))) {
                sessionMods = await new SessionMods(store).Prepare(address, number, password, true, Confirm);
                if (sessionMods == null) return;
            }
            WriteVoiceFiles();
            if (launch.Start(true, address, false, number, password, true, sessionMods)) {
                Toast(T("Game launched. Connecting when your character loads."));
                if (store.Data.Settings.MinimizeOnLaunch) WindowState = WindowState.Minimized;
            }
        } finally {UpdatePlay();}
    }

    void PollChat()
    {
        if (!lobbyActive) return;
        try {
            var result = NativeNetwork.Poll();
            if (chatStatus != null) {
                var online = result.GetProperty("online").GetBoolean();
                chatStatus.Text = online ? T("● online") : T("Connecting…");
                chatStatus.Foreground = C(online ? MpGreen : MpMuted);
            }
            var first = result.GetProperty("first").GetUInt32();
            var changed = first != firstHistory;
            firstHistory = first;
            foreach (var line in result.GetProperty("lines").EnumerateArray()) {var seq = line.GetProperty("seq").GetUInt32(); changed |= !messages.ContainsKey(seq); messages[seq] = new ChatLine(line.GetProperty("time").GetUInt32(), line.GetProperty("nick").GetString() ?? "", line.GetProperty("text").GetString() ?? "");}
            while (messages.Count > 1000) messages.Remove(messages.Keys.First());
            if (changed) RenderChat();
            if (result.GetProperty("denied").GetInt32() != 0) Toast(T("Server rate limit reached."));
        } catch (Exception error) {chatTimer.Stop(); Log(error.Message); Toast(error.Message);}
    }
    void RenderChat()
    {
        if (chatLines == null) return; chatLines.Children.Clear();
        if (messages.Count == 0) {chatLines.Children.Add(Cell(T("No messages yet"), 11, MpDim)); return;}
        if (messages.Keys.First() > firstHistory && firstHistory > 0) {
            var older = Button(T("Earlier messages"), () => {if (lobbyActive) NativeNetwork.History(messages.Keys.First());});
            older.Padding = new Thickness(0, 0, 0, 6); older.Background = Brushes.Transparent; older.BorderThickness = new Thickness(0); older.FontSize = 10; older.Foreground = C(MpMuted);
            chatLines.Children.Add(older);
        }
        foreach (var (_, line) in messages) {
            var head = new TextBlock {Margin = new Thickness(0, 0, 0, 1)};
            head.Inlines.Add(new System.Windows.Documents.Run(line.Nick) {Foreground = C(MpPink), FontWeight = FontWeights.SemiBold, FontSize = 12});
            head.Inlines.Add(new System.Windows.Documents.Run("  " + DateTimeOffset.FromUnixTimeSeconds(line.Time).ToLocalTime().ToString("HH:mm")) {Foreground = C(MpDim), FontSize = 9});
            var text = Text(line.Text, 11.5, MpText); text.Margin = new Thickness(0, 0, 0, 9);
            chatLines.Children.Add(head); chatLines.Children.Add(text);
        }
        chatScroll?.ScrollToEnd();
    }
}

}
