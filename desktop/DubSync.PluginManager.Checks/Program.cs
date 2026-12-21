using System.IO.Compression;
using System.Text;
using System.Text.Json;
using DubSync.PluginManager.Core;

Console.OutputEncoding = Encoding.UTF8;
var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "ok  " : "ERRO")} {name}");
    if (!ok) failures++;
}
async Task<string?> Refused(Func<Task> action)
{
    try { await action(); return null; }
    catch (ManagerException error) { return error.Message; }
}

var temp = Directory.CreateTempSubdirectory("dubsync-checks").FullName;
try
{
    // Repository addresses
    Check("GitHub curto", RepositoryClient.CatalogLocation("ana/dublagens") == "https://raw.githubusercontent.com/ana/dublagens/HEAD/catalog.json");
    Check("GitHub por link", RepositoryClient.CatalogLocation("https://github.com/ana/dublagens.git") == "https://raw.githubusercontent.com/ana/dublagens/HEAD/catalog.json");
    Check("pasta", RepositoryClient.CatalogLocation(@"C:\dubs") == @"C:\dubs\catalog.json");
    Check("http recusado", await Refused(() => Task.FromResult(RepositoryClient.CatalogLocation("http://exemplo.com/x"))) is not null);

    // Store scanning
    var library = Path.Combine(temp, "Steam");
    var game = Path.Combine(library, "steamapps", "common", "Meu Jogo");
    Directory.CreateDirectory(Path.Combine(game, "TRACKS"));
    File.WriteAllText(Path.Combine(library, "steamapps", "appmanifest_10.acf"), "\"AppState\"\n{\n\t\"appid\"\t\t\"10\"\n\t\"name\"\t\t\"Meu Jogo\"\n\t\"installdir\"\t\t\"Meu Jogo\"\n}");
    var steam = GameScanner.ScanSteam([library]);
    Check("Steam", steam is [{ StoreId: "10", Title: "Meu Jogo" }]);
    var manifests = Directory.CreateDirectory(Path.Combine(temp, "Epic")).FullName;
    File.WriteAllText(Path.Combine(manifests, "a.item"), JsonSerializer.Serialize(new { DisplayName = "Outro Jogo", AppName = "Outro", MainGameAppName = "Outro", InstallLocation = game }));
    File.WriteAllText(Path.Combine(manifests, "b.item"), JsonSerializer.Serialize(new { DisplayName = "DLC", AppName = "Dlc", MainGameAppName = "Outro", InstallLocation = game }));
    var epic = GameScanner.ScanEpic(manifests);
    Check("Epic sem DLC", epic is [{ StoreId: "Outro", Store: "Epic Games" }]);
    Check("casa pelo id", GameScanner.Matches(new() { SteamAppId = "10" }, steam[0]) && !GameScanner.Matches(new() { SteamAppId = "11", Title = "Meu Jogo" }, steam[0]));
    Check("casa pela pasta em outra loja", GameScanner.Matches(new() { SteamAppId = "11", Folders = ["Meu Jogo"] }, epic[0]));

    // Install, update, restore
    async Task<string> Hash(string text) { var file = Path.Combine(temp, "h"); await File.WriteAllTextAsync(file, text); return await GamePaths.HashAsync(file); }
    async Task<string> Pack(string name, params (string Path, string Dubbed, string Original)[] files)
    {
        var zip = Path.Combine(temp, name + ".zip");
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        void Add(string entry, string text) { using var writer = new StreamWriter(archive.CreateEntry(entry).Open()); writer.Write(text); }
        var list = new List<object>();
        foreach (var file in files)
        {
            Add("pack/arquivos/" + file.Path, file.Dubbed);
            list.Add(new { path = file.Path, sha256 = await Hash(file.Dubbed), original_sha256 = await Hash(file.Original) });
        }
        Add("pack/manifest.json", JsonSerializer.Serialize(new { format = "dubsync-voice-pack/1", files = list }));
        return zip;
    }
    string a = Path.Combine(game, "TRACKS", "A.OGG"), b = Path.Combine(game, "TRACKS", "B.OGG");
    void Reset() { File.WriteAllText(a, "orig A"); File.WriteAllText(b, "orig B"); }
    Reset();
    CatalogDub Dub(string version) => new() { Id = "jogo-pt-br", Version = version };
    var first = await Pack("v1", ("TRACKS/A.OGG", "dub A", "orig A"), ("TRACKS/B.OGG", "dub B", "orig B"));
    var second = await Pack("v2", ("TRACKS/A.OGG", "dub A2", "orig A"));
    var installed = await PackInstaller.InstallAsync(first, game, Dub("v1"));
    Check("instala", installed.Installed == 2 && File.ReadAllText(a) == "dub A" && PackInstaller.InstalledVersion(game, "jogo-pt-br") == "v1");
    await PackInstaller.InstallAsync(second, game, Dub("v2"));
    Check("atualiza e devolve o que saiu", File.ReadAllText(a) == "dub A2" && File.ReadAllText(b) == "orig B" && PackInstaller.InstalledVersion(game, "jogo-pt-br") == "v2");
    Check("restaura", await PackInstaller.RestoreAsync(game, "jogo-pt-br") == 1 && File.ReadAllText(a) == "orig A" && PackInstaller.InstalledVersion(game, "jogo-pt-br") is null);

    await PackInstaller.InstallAsync(second, game, Dub("v2"));
    File.WriteAllText(a, "jogo atualizado");
    await PackInstaller.RestoreAsync(game, "jogo-pt-br");
    Check("não desfaz atualização do jogo", File.ReadAllText(a) == "jogo atualizado");
    var other = await Pack("v3", ("TRACKS/A.OGG", "dub", "outra versão"));
    Check("versão diferente do jogo é recusada", await Refused(() => PackInstaller.InstallAsync(other, game, Dub("v3"))) is not null && File.ReadAllText(a) == "jogo atualizado");

    // Hostile packs
    Reset();
    File.WriteAllText(Path.Combine(game, "jogo.exe"), "exe");
    var program = await Pack("exe", ("jogo.exe", "virus", "exe"));
    Check("não troca programa", await Refused(() => PackInstaller.InstallAsync(program, game, Dub("x"))) is not null && File.ReadAllText(Path.Combine(game, "jogo.exe")) == "exe");
    File.WriteAllText(Path.Combine(library, "steamapps", "common", "fora.ogg"), "fora");
    var escape = await Pack("escape", ("../fora.ogg", "x", "fora"));
    Check("não sai da pasta do jogo", await Refused(() => PackInstaller.InstallAsync(escape, game, Dub("x"))) is not null && File.ReadAllText(Path.Combine(library, "steamapps", "common", "fora.ogg")) == "fora");

    // End to end with a repository folder made by DubSync and a copy of the game
    if (args.Length == 2)
    {
        var client = new RepositoryClient();
        var catalog = await client.LoadAsync(args[0]);
        var dub = catalog.Dubs[0];
        var found = GameScanner.Scan().Where(item => GameScanner.Matches(dub.Game, item)).ToList();
        Console.WriteLine($"     {dub.Id} {dub.Version} · jogo: {string.Join(", ", found.Select(item => item.Folder))}");
        Check("acha o jogo de verdade", found.Count == 1);
        var bytes = await Task.WhenAll(Directory.GetFiles(args[1], "*.ogg", SearchOption.AllDirectories).Select(async file => (file, hash: await GamePaths.HashAsync(file))));
        var zip = await client.DownloadAsync(dub, temp, null);
        var result = await PackInstaller.InstallAsync(zip, args[1], dub);
        Check("instala o pacote do DubSync na cópia", result.Installed == dub.Files && result.Skipped.Count == 0);
        await PackInstaller.RestoreAsync(args[1], dub.Id);
        var same = true;
        foreach (var (file, hash) in bytes) same &= await GamePaths.HashAsync(file) == hash;
        Check("cópia volta ao original", same);
        dub.Sha256 = new string('0', 64);
        Check("pacote adulterado é recusado", await Refused(() => client.DownloadAsync(dub, temp, null)) is not null);
    }
}
finally { Directory.Delete(temp, true); }
Console.WriteLine(failures == 0 ? "Tudo certo." : $"{failures} falha(s).");
return failures == 0 ? 0 : 1;
