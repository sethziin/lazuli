#if DEBUG
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Lazuli.Contracts;
using Lazuli.UI.Backends;
using Lazuli.UI.Mocks;
using Lazuli.UI.Services;
using Lazuli.UI.ViewModels;

namespace Lazuli.UI;

/// <summary>
/// Testes da arquitetura de backends (chamados pelo SelfTest, só em Debug; escrevem apenas dentro da pasta de teste).
/// Usam o backend de teste de verdade (backends\Lazuli.Backend.TestFixture, copiado para test-fixtures\fixture\ no build Debug),
/// então o carregamento passa pelo mesmo caminho dos plugins reais: manifesto → hashes → AssemblyLoadContext → fábrica.
/// </summary>
public static class BackendTests
{
    private static void Check(string name, bool ok, string? detail = null) => SelfTest.Check(name, ok, detail);

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var d in Directory.GetDirectories(src, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(d.Replace(src, dst));
        foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories)) File.Copy(f, f.Replace(src, dst), true);
    }

    private static BackendEntry EntryAt(string dir) => new(dir, BackendManifest.Parse(File.ReadAllText(Path.Combine(dir, BackendManifest.FileName))));

    private static string? Throws(Action a)
    {
        try { a(); return null; }
        catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
    }

    private static void RewriteManifest(string dir, Func<string, string> edit)
    {
        var p = Path.Combine(dir, BackendManifest.FileName);
        File.WriteAllText(p, edit(File.ReadAllText(p)));
    }

    public static async Task RunAsync(string root)
    {
        var work = Path.Combine(root, "backend-tests");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);

        var fixtureSrc = Path.Combine(AppContext.BaseDirectory, "test-fixtures", "fixture");
        Check("backends: fixture de teste foi copiado pelo build", File.Exists(Path.Combine(fixtureSrc, BackendManifest.FileName)), fixtureSrc);
        if (!Directory.Exists(fixtureSrc)) return;

        // ---------- manifesto ----------
        var good = File.ReadAllText(Path.Combine(fixtureSrc, BackendManifest.FileName));
        var m = BackendManifest.Parse(good);
        Check("manifesto: lê o do fixture", m.Id == "fixture" && m.ContractVersion == ContractInfo.Version && !m.RequiresAdmin && m.Files.ContainsKey(m.Assembly), m.Id);
        Check("manifesto: lista também o deps.json (hash)", m.Files.Keys.Any(k => k.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)));
        Check("manifesto: não lista o Lazuli.Contracts nem o pdb", !m.Files.Keys.Any(k => k.StartsWith("Lazuli.Contracts") || k.EndsWith(".pdb")));

        var h = new string('a', 64);
        string Mk(string id = "x1", string asm = "a.dll", string files = "", string extra = "\"contractVersion\":1,") =>
            $"{{\"id\":\"{id}\",\"displayName\":\"X\",\"assembly\":\"{asm}\",\"factory\":\"T\",{extra}\"files\":{{{(files == "" ? $"\"a.dll\":\"{h}\"" : files)}}}}}";
        Check("manifesto: aceita um mínimo válido", Throws(() => BackendManifest.Parse(Mk())) is null);
        Check("manifesto: JSON quebrado é recusado", Throws(() => BackendManifest.Parse("{ nao eh json")) is { } e1 && e1.StartsWith("FormatException"));
        Check("manifesto: falta campo", Throws(() => BackendManifest.Parse("{\"id\":\"x1\"}")) is not null);
        Check("manifesto: id 'demo' é reservado", Throws(() => BackendManifest.Parse(Mk(id: "demo"))) is not null);
        Check("manifesto: id com maiúscula/espaço é recusado", Throws(() => BackendManifest.Parse(Mk(id: "Meu Backend"))) is not null);
        Check("manifesto: assembly fora da pasta é recusado", Throws(() => BackendManifest.Parse(Mk(asm: "../a.dll"))) is not null);
        Check("manifesto: caminho absoluto em files é recusado", Throws(() => BackendManifest.Parse(Mk(files: $"\"a.dll\":\"{h}\",\"C:/x.dll\":\"{h}\""))) is not null);
        Check("manifesto: SHA-256 curto é recusado", Throws(() => BackendManifest.Parse(Mk(files: "\"a.dll\":\"abc\""))) is not null);
        Check("manifesto: assembly precisa estar em files", Throws(() => BackendManifest.Parse(Mk(files: $"\"b.dll\":\"{h}\""))) is not null);
        Check("manifesto: sem contractVersion é recusado", Throws(() => BackendManifest.Parse(Mk(extra: ""))) is not null);

        // ---------- descoberta ----------
        var empty = Path.Combine(work, "vazio");
        Directory.CreateDirectory(empty);
        Check("descoberta: pasta inexistente = nenhum backend", BackendCatalog.Discover(Path.Combine(work, "nao-existe")).Backends.Count == 0);
        Check("descoberta: pasta vazia = nenhum backend e nenhum problema", BackendCatalog.Discover(empty) is { Backends.Count: 0, Problems.Count: 0 });

        var rootOk = Path.Combine(work, "ok", "backends");
        CopyDir(fixtureSrc, Path.Combine(rootOk, "fixture"));
        var d1 = BackendCatalog.Discover(rootOk);
        Check("descoberta: acha o fixture sem problemas", d1.Backends.Count == 1 && d1.Problems.Count == 0 && d1.Backends[0].Manifest.Id == "fixture");

        var rootBad = Path.Combine(work, "ruins", "backends");
        CopyDir(fixtureSrc, Path.Combine(rootBad, "a-bom"));
        Directory.CreateDirectory(Path.Combine(rootBad, "b-sem-manifesto"));
        Directory.CreateDirectory(Path.Combine(rootBad, "c-json-quebrado"));
        File.WriteAllText(Path.Combine(rootBad, "c-json-quebrado", BackendManifest.FileName), "{ quebrado");
        CopyDir(fixtureSrc, Path.Combine(rootBad, "d-contrato-novo"));
        RewriteManifest(Path.Combine(rootBad, "d-contrato-novo"), t => t.Replace("\"contractVersion\": 1", "\"contractVersion\": 99"));
        CopyDir(fixtureSrc, Path.Combine(rootBad, "e-id-repetido"));
        var d2 = BackendCatalog.Discover(rootBad);
        Check("descoberta: pastas ruins viram problemas, a boa continua", d2.Backends.Count == 1 && d2.Problems.Count == 4, $"{d2.Backends.Count}/{d2.Problems.Count}");
        Check("descoberta: contrato diferente é avisado com as duas versões", d2.Problems.Any(p => p.Message.Contains("v99") && p.Message.Contains($"v{ContractInfo.Version}")));
        Check("descoberta: id repetido é ignorado", d2.Problems.Any(p => p.Message.Contains("already exists")));

        // ---------- integridade ----------
        var okEntry = d1.Backends[0];
        Check("integridade: fixture íntegro passa", Throws(() => BackendCatalog.VerifyIntegrity(okEntry)) is null);

        var tamper = Path.Combine(work, "t-adulterado");
        CopyDir(Path.Combine(rootOk, "fixture"), tamper);
        var dllPath = Path.Combine(tamper, m.Assembly);
        var bytes = File.ReadAllBytes(dllPath);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(dllPath, bytes);
        Check("integridade: 1 byte trocado é detectado", Throws(() => BackendCatalog.VerifyIntegrity(EntryAt(tamper))) is { } e2 && e2.Contains("Integrity"), Throws(() => BackendCatalog.VerifyIntegrity(EntryAt(tamper))));

        var missing = Path.Combine(work, "t-faltando");
        CopyDir(Path.Combine(rootOk, "fixture"), missing);
        File.Delete(Path.Combine(missing, m.Files.Keys.First(k => k.EndsWith(".deps.json"))));
        Check("integridade: arquivo listado ausente é detectado", Throws(() => BackendCatalog.VerifyIntegrity(EntryAt(missing))) is { } e3 && e3.Contains("Missing file"));

        var extraDll = Path.Combine(work, "t-dll-solta");
        CopyDir(Path.Combine(rootOk, "fixture"), extraDll);
        File.WriteAllBytes(Path.Combine(extraDll, "solta.dll"), [1, 2, 3]);
        Check("integridade: DLL fora do manifesto é recusada", Throws(() => BackendCatalog.VerifyIntegrity(EntryAt(extraDll))) is { } e4 && e4.Contains("not listed"));

        var extraSub = Path.Combine(work, "t-dll-subpasta");
        CopyDir(Path.Combine(rootOk, "fixture"), extraSub);
        Directory.CreateDirectory(Path.Combine(extraSub, "nativos"));
        File.WriteAllBytes(Path.Combine(extraSub, "nativos", "x.EXE"), [1]);
        Check("integridade: binário solto em subpasta (qualquer caixa) é recusado", Throws(() => BackendCatalog.VerifyIntegrity(EntryAt(extraSub))) is { } e5 && e5.Contains("not listed"));

        var extraTxt = Path.Combine(work, "t-txt");
        CopyDir(Path.Combine(rootOk, "fixture"), extraTxt);
        File.WriteAllText(Path.Combine(extraTxt, "LEIA-ME.txt"), "oi");
        Check("integridade: arquivo que não é binário pode ficar na pasta", Throws(() => BackendCatalog.VerifyIntegrity(EntryAt(extraTxt))) is null);

        var wrongHash = Path.Combine(work, "t-hash-errado");
        CopyDir(Path.Combine(rootOk, "fixture"), wrongHash);
        RewriteManifest(wrongHash, t => t.Replace(m.Files[m.Assembly], new string('0', 64)));
        Check("integridade: hash do manifesto errado é detectado", Throws(() => BackendCatalog.VerifyIntegrity(EntryAt(wrongHash))) is { } e6 && e6.Contains("Integrity"));

        // ---------- carregamento ----------
        var loaded = BackendCatalog.Load(okEntry);
        Check("carga: Info vem do código do backend", loaded.Info.Id == "fixture" && loaded.Info.TargetName == "Alvo de teste" && loaded.Info.Capabilities == (BackendCapabilities.ListClients | BackendCapabilities.LogStream));
        Check("carga: fábrica declara a versão do contrato", loaded.Factory.ContractVersion == ContractInfo.Version);

        var ctx = new BackendContext(Path.GetFullPath(okEntry.Directory), Path.Combine(work, "data"), new Version(1, 2, 3));
        var session = loaded.Factory.Create(ctx);
        var asm = session.GetType().Assembly;
        Check("carga: sessão vem de um contexto de carga próprio (não o padrão)", AssemblyLoadContext.GetLoadContext(asm) is { } alc && alc != AssemblyLoadContext.Default && alc.Name == "backend:fixture");
        Check("carga: Lazuli.Contracts não foi duplicado (mesmo tipo dos dois lados)",
            AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "Lazuli.Contracts") == 1);
        Check("carga: a sessão enxerga a pasta do backend pelo contexto", session.StatusText.Contains(Path.GetFullPath(okEntry.Directory)));
        Check("carga: IsAttached começa falso", !session.IsAttached);
        var evt = new List<LogLine>();
        session.LogReceived += evt.Add;
        var att = await session.AttachAsync();
        Check("carga: Attach funciona e o evento de log chega", session.IsAttached && att[0].Text == "fixture: anexado" && evt.Count == 1);
        var run = await session.RunAsync("print(1)");
        Check("carga: Run devolve o texto previsto", run[0].Text == "fixture: 8 caracteres", run[0].Text);
        var runOn = await session.RunOnAsync("ab", [7]);
        Check("carga: RunOnAsync usa o padrão da interface (sem PerClientRun)", runOn[0].Text == "fixture: 2 caracteres");
        Check("carga: GetClients devolve o cliente do backend", session.GetClients() is [{ Pid: 1234, Attached: true }]);
        var kill = await session.KillAsync(null);
        Check("carga: KillAsync padrão avisa que não encerra o alvo", kill[0].Level == LogLevel.Warning);

        Check("carga: tipo inexistente em 'factory' é recusado",
            Throws(() => BackendCatalog.Load(Mutated("t-tipo", t => t.Replace("Lazuli.TestFixture.FixtureFactory", "Nao.Existe")))) is { } e7 && e7.Contains("doesn't exist"));
        Check("carga: id do manifesto diferente do que o backend declara é recusado",
            Throws(() => BackendCatalog.Load(Mutated("t-id", t => t.Replace("\"id\": \"fixture\"", "\"id\": \"outro\"")))) is { } e8 && e8.Contains("doesn't match"));
        Check("carga: requiresAdmin diferente do que o backend declara é recusado",
            Throws(() => BackendCatalog.Load(Mutated("t-admin", t => t.Replace("\"requiresAdmin\": false", "\"requiresAdmin\": true")))) is { } e9 && e9.Contains("requiresAdmin"));
        Check("carga: backend adulterado não chega a carregar", Throws(() => BackendCatalog.Load(EntryAt(tamper))) is { } e10 && e10.Contains("Integrity"));

        BackendEntry Mutated(string name, Func<string, string> edit)
        {
            var dir = Path.Combine(work, name);
            CopyDir(Path.Combine(rootOk, "fixture"), dir);
            RewriteManifest(dir, edit);
            return EntryAt(dir);
        }

        // ---------- escolha do backend ----------
        var none = BackendDiscovery.Empty;
        var warn = new List<string>();
        Check("escolha: sem id e sem backends = demonstração", BackendHost.Pick(null, none, warn) is null && warn.Count == 0);
        Check("escolha: sem id e 1 backend = esse backend", BackendHost.Pick(null, d1, warn)?.Manifest.Id == "fixture");
        var two = new BackendDiscovery([okEntry, okEntry with { Manifest = okEntry.Manifest with { Id = "outro" } }], []);
        var warnTwo = new List<string>();
        Check("escolha: sem id e 2 backends = demonstração (não adivinha), com aviso que diz o que fazer",
            BackendHost.Pick(null, two, warnTwo) is null && warnTwo.Count == 1 && warnTwo[0].Contains("fixture") && warnTwo[0].Contains("outro") && warnTwo[0].Contains("Settings"));
        BackendEntry Named(string id) => okEntry with { Manifest = okEntry.Manifest with { Id = id } };
        string? Default(params string[] ids) { var w = new List<string>(); var r = BackendHost.Pick(null, new BackendDiscovery(ids.Select(Named).ToList(), []), w)?.Manifest.Id; return w.Count == 0 ? r : "AVISO:" + r; }
        Check("escolha: vários sem id seguem a ordem solara > madium > xeno, sem aviso (quem atualiza do Solara continua nele)",
            Default("xeno", "madium", "solara") == "solara" && Default("xeno", "madium") == "madium" && Default("madium", "solara") == "solara" && Default("xeno", "solara") == "solara");
        Check("escolha: o Xeno (pede administrador) só é padrão quando é a única opção conhecida", Default("xeno", "outro") == "xeno" && Default("outro", "fixture") == "AVISO:");
        Check("auto: ordem solara > madium > xeno > desconhecidos (o que pede administrador fica para o fim)",
            string.Join(",", BackendHost.AutoOrder(new BackendDiscovery(new[] { "xeno", "fixture", "madium", "solara" }.Select(Named).ToList(), [])).Select(e => e.Manifest.Id)) == "solara,madium,xeno,fixture");
        Check("escolha: 'demo' = demonstração, sem aviso", BackendHost.Pick("demo", d1, warn) is null && warn.Count == 0);
        Check("escolha: id explícito vence", BackendHost.Pick("outro", two, warn)?.Manifest.Id == "outro");
        Check("escolha: id que não existe = demonstração com aviso", BackendHost.Pick("sumiu", d1, warn) is null && warn.Count == 1 && warn[0].Contains("sumiu"));

        var host = new Version(1, 0, 0);
        var dataRoot = Path.Combine(work, "dados");
        var r1 = BackendHost.Resolve(null, rootOk, host, dataRoot);
        Check("Resolve: carrega o único backend instalado", r1.Info.Id == "fixture" && r1.Session.GetType().Name == "FixtureSession" && r1.Warnings.Count == 0);
        Check("Resolve: cria a pasta de dados do backend", Directory.Exists(Path.Combine(dataRoot, "fixture")));
        Check("Resolve: atualiza BackendHost.Current e o nome mostrado em Sobre", BackendHost.Current.Id == "fixture" && Updates.AppInfo.BackendName.Contains("Fixture de teste"));
        var r2 = BackendHost.Resolve("demo", rootOk, host, dataRoot);
        Check("Resolve('demo'): MockRunSession, mesmo com plugin instalado", r2.Session is MockRunSession && r2.Info.Id == "demo" && Updates.AppInfo.BackendName.Contains("demo"));
        var r3 = BackendHost.Resolve("sumiu", rootOk, host, dataRoot);
        Check("Resolve: id desconhecido cai na demonstração com aviso", r3.Session is MockRunSession && r3.Warnings.Any(w => w.Contains("sumiu")));
        var r4 = BackendHost.Resolve("fixture", Path.Combine(work, "ruins-2"), host, dataRoot);
        Check("Resolve: pasta de backends inexistente cai na demonstração", r4.Session is MockRunSession);
        var rootTamper = Path.Combine(work, "adulterado", "backends");
        CopyDir(tamper, Path.Combine(rootTamper, "fixture"));
        var r5 = BackendHost.Resolve("fixture", rootTamper, host, dataRoot);
        Check("Resolve: backend adulterado cai na demonstração e explica por quê", r5.Session is MockRunSession && r5.Warnings.Any(w => w.Contains("Integrity") && w.Contains("demo")));
        var r6 = BackendHost.Resolve(null, rootBad, host, dataRoot);
        Check("Resolve: avisos de pastas ignoradas chegam ao usuário", r6.Warnings.Count >= 4 && r6.Info.Id == "fixture");
        BackendHost.Resolve("demo", rootOk, host, dataRoot); // deixa o estado global como no início

        // ---------- configurações ----------
        var s = new AppSettings();
        Check("config: BackendId começa nulo (automático)", s.BackendId is null);
        s.BackendId = "xeno";
        var json = JsonSerializer.Serialize(s);
        Check("config: BackendId é gravado e lido", JsonSerializer.Deserialize<AppSettings>(json)?.BackendId == "xeno");
        Check("config: arquivo antigo sem BackendId continua válido", JsonSerializer.Deserialize<AppSettings>("{\"EditorFontSize\":15}") is { BackendId: null, EditorFontSize: 15 });
        s.CopyFrom(new AppSettings());
        Check("config: 'Restaurar padrões' não troca o backend", s.BackendId == "xeno");

        // ---------- o que a UI oferece ----------
        var vmDemo = new MainViewModel(new MockScriptLibrary(), new MockRunSession(), new AppSettings { RestoreTabs = false }) { PersistenceEnabled = false };
        var vmFix = new MainViewModel(new MockScriptLibrary(), session, new AppSettings { RestoreTabs = false }) { PersistenceEnabled = false, Backend = loaded.Info };
        Check("UI: demonstração oferece lista de clientes e encerrar", vmDemo.CanListClients && vmDemo.CanKill);
        Check("UI: backend sem KillTarget esconde o encerrar, com ListClients mostra a lista", !vmFix.CanKill && vmFix.CanListClients);
        int[]? Selected(MainViewModel vm)
        {
            vm.Clients.Add(new RobloxClient(55) { IsSelected = true });
            return (int[]?)typeof(MainViewModel).GetMethod("SelectedPids", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, null);
        }
        Check("UI: com PerClientRun, os clientes marcados viram PIDs", Selected(vmDemo) is [55]);
        Check("UI: sem PerClientRun, executa em todos (não finge escolher)", Selected(vmFix) is null);

        // ---------- elevação ----------
        var table = new[] { (true, false, false, true), (true, false, true, false), (true, true, false, false), (true, true, true, false),
                            (false, false, false, false), (false, false, true, false), (false, true, false, false), (false, true, true, false) };
        Check("elevação: só relança se exige admin, não é admin e ainda não relançou",
            table.All(t => ElevationGate.ShouldRelaunch(t.Item1, t.Item2, t.Item3) == t.Item4));
        Check("elevação: IsAdmin não lança exceção", Throws(() => ElevationGate.IsAdmin()) is null);

        // ---------- versão do alvo indicada pelo backend (pasta externa) ----------
        // backend antigo (que não conhece os membros novos do contrato) cai nos padrões: baixa a versão oficial, sem pasta própria
        Check("contrato: padrões seguros para backends que não declaram versão", session.FindTargetInstall("version-0123456789abcdef") is null && session.CanDownloadTargetVersion && session.TargetVersionHelp is null);
        var cleanDir = Path.Combine(work, "pasta-limpa"); Directory.CreateDirectory(cleanDir);
        var patchedDir = Path.Combine(work, "pasta-patchada"); Directory.CreateDirectory(patchedDir); File.WriteAllText(Path.Combine(patchedDir, "RobloxPlayerBeta_old.dll"), "x");
        var madiumDir = Path.Combine(work, "pasta-madium"); Directory.CreateDirectory(madiumDir); File.WriteAllText(Path.Combine(madiumDir, "Madium.dll"), "x");
        Check("contrato: pasta oficial serve, pasta patchada por outro (RobloxPlayerBeta_old.dll ou Madium.dll) não serve ao backend padrão",
            session.IsTargetInstallReady(cleanDir) && !session.IsTargetInstallReady(patchedDir) && !session.IsTargetInstallReady(madiumDir));
        const string ver = "version-0123456789abcdef";
        var verRoot = Path.Combine(work, "versions"); var allowed = new[] { verRoot };
        string MakeInstall(string parent, string name, bool exe = true)
        {
            var d = Path.Combine(parent, name); Directory.CreateDirectory(d);
            if (exe) File.WriteAllText(Path.Combine(d, RobloxDeployer.PlayerExe), "x");
            return d;
        }
        var okDir = MakeInstall(verRoot, ver);
        Check("pasta do backend: aceita a versão certa dentro de uma raiz permitida", RobloxDeployer.IsSafeInstallDir(okDir, ver, allowed));
        Check("pasta do backend: recusa nome de pasta diferente da versão", !RobloxDeployer.IsSafeInstallDir(MakeInstall(verRoot, "version-fedcba9876543210"), ver, allowed));
        Check("pasta do backend: recusa raiz não permitida", !RobloxDeployer.IsSafeInstallDir(MakeInstall(Path.Combine(work, "outra"), ver), ver, allowed));
        Check("pasta do backend: recusa '..' escapando da raiz", !RobloxDeployer.IsSafeInstallDir(Path.Combine(verRoot, "..", "outra", ver), ver, allowed));
        Check("pasta do backend: recusa pasta sem o RobloxPlayerBeta.exe", !RobloxDeployer.IsSafeInstallDir(MakeInstall(Path.Combine(work, "vazia-pai"), ver, exe: false), ver, [Path.Combine(work, "vazia-pai")]));
        Check("pasta do backend: recusa versão inválida, null e vazio", !RobloxDeployer.IsSafeInstallDir(okDir, "../x", allowed) && !RobloxDeployer.IsSafeInstallDir(null, ver, allowed) && !RobloxDeployer.IsSafeInstallDir("", ver, allowed));
        Check("pasta do backend: aceita só a pasta de instalação padrão como padrão (a nossa temporária não está nela)", !RobloxDeployer.IsSafeInstallDir(okDir, ver));

        // ---------- informações de versão (só para mostrar): Roblox LIVE e rastreador weao.xyz ----------
        Check("intel: versão LIVE do Roblox (resposta real)", Services.RobloxIntel.ParseLive("{\"version\":\"0.748.0.7481526\",\"clientVersionUpload\":\"version-2c6fd5e09aaf4cfa\",\"bootstrapperVersion\":\"\"}") == "version-2c6fd5e09aaf4cfa");
        Check("intel: versão LIVE inválida/ausente = null", Services.RobloxIntel.ParseLive("{\"clientVersionUpload\":\"../../x\"}") is null && Services.RobloxIntel.ParseLive("{}") is null && Services.RobloxIntel.ParseLive("[") is null && Services.RobloxIntel.ParseLive(null) is null);
        const string trackerJson = "[{\"title\":\"Potassium\",\"version\":\"1.0\",\"platform\":\"Windows\"},{\"title\":\"Madium\",\"version\":\"3.0.0\",\"updatedDate\":\"11/25/2026 at 1:55 PM UTC\",\"rbxversion\":\"version-2C6FD5E09AAF4CFA\",\"updateStatus\":true,\"platform\":\"Windows\"},"
            + "{\"title\":\"Xeno\",\"version\":\"1.3.65\",\"rbxversion\":\"nao-e-versao\",\"updateStatus\":false,\"platform\":\"Windows\"},{\"title\":\"Solara\",\"version\":\"<script>\",\"platform\":\"Windows\"},{\"title\":\"Mac\",\"version\":\"1.0\",\"platform\":\"Mac\"}]";
        Check("intel: rastreador acha o executor pelo nome e valida os campos",
            Services.RobloxIntel.ParseTracker(trackerJson, "madium") is { Version: "3.0.0", RobloxVersion: "version-2c6fd5e09aaf4cfa", Updated: true });
        Check("intel: rastreador descarta rbxversion inválida mas mantém o resto", Services.RobloxIntel.ParseTracker(trackerJson, "Xeno") is { Version: "1.3.65", RobloxVersion: null, Updated: false });
        Check("intel: rastreador recusa versão com texto perigoso, executor ausente, outra plataforma e JSON quebrado",
            Services.RobloxIntel.ParseTracker(trackerJson, "Solara") is null && Services.RobloxIntel.ParseTracker(trackerJson, "Velocity") is null
            && Services.RobloxIntel.ParseTracker(trackerJson, "Mac") is null && Services.RobloxIntel.ParseTracker("{{", "Xeno") is null && Services.RobloxIntel.ParseTracker("{\"a\":1}", "Xeno") is null);

        // ---------- Auto-execute: pasta Autoexec ----------
        var aeDir = Path.Combine(work, "autoexec"); Directory.CreateDirectory(aeDir);
        File.WriteAllText(Path.Combine(aeDir, "b-second.lua"), "print('2')");
        File.WriteAllText(Path.Combine(aeDir, "A-first.luau"), "print('1')");
        File.WriteAllText(Path.Combine(aeDir, "c-third.txt"), "print('3')");
        File.WriteAllText(Path.Combine(aeDir, "ignored.exe"), "x");
        File.WriteAllText(Path.Combine(aeDir, "empty.lua"), "");
        File.WriteAllBytes(Path.Combine(aeDir, "huge.lua"), new byte[(int)Services.AutoExecStore.MaxBytes + 10]);
        Directory.CreateDirectory(Path.Combine(aeDir, "sub")); File.WriteAllText(Path.Combine(aeDir, "sub", "nested.lua"), "x");
        Check("autoexec: lista só .lua/.luau/.txt do nível de cima, sem vazios nem grandes, em ordem alfabética",
            string.Join(",", Services.AutoExecStore.List(aeDir).Select(f => f.Name)) == "A-first.luau,b-second.lua,c-third.txt");
        Check("autoexec: pasta inexistente = lista vazia", Services.AutoExecStore.List(Path.Combine(work, "nao-existe")).Count == 0);
        File.WriteAllBytes(Path.Combine(aeDir, "bom-bom.lua"), [0xEF, 0xBB, 0xBF, (byte)'o', (byte)'k']);
        File.WriteAllBytes(Path.Combine(aeDir, "ruim.lua"), [0xFF, 0xFE, 0x00, 0x80, 0x81]);
        Check("autoexec: lê UTF-8 (tirando o BOM) e recusa bytes inválidos com o motivo",
            Services.AutoExecStore.Read(Path.Combine(aeDir, "bom-bom.lua"), out _) == "ok"
            && Services.AutoExecStore.Read(Path.Combine(aeDir, "ruim.lua"), out var badErr) is null && badErr!.Contains("UTF-8")
            && Services.AutoExecStore.Read(Path.Combine(aeDir, "sumiu.lua"), out var goneErr) is null && goneErr is not null);
        File.Delete(Path.Combine(aeDir, "bom-bom.lua")); File.Delete(Path.Combine(aeDir, "ruim.lua"));

        var rec = new RecordingSession();
        var vmAe = new MainViewModel(new MockScriptLibrary(), rec, new AppSettings { RestoreTabs = false }) { PersistenceEnabled = false, AutoExecFolder = aeDir };
        vmAe.IsAttached = true;
        await vmAe.RunAutoExecAsync();
        Check("autoexec: roda os scripts na ordem alfabética, em todos os clientes (pids null)", string.Join("|", rec.Ran) == "print('1')|print('2')|print('3')" && rec.Pids.All(p => p is null));
        rec.Ran.Clear();
        vmAe.Settings.AutoExecDisabled.Add("b-second.lua");
        await vmAe.RunAutoExecAsync();
        Check("autoexec: script desligado não roda", string.Join("|", rec.Ran) == "print('1')|print('3')");
        rec.Ran.Clear(); rec.ThrowOnce = true;
        await vmAe.RunAutoExecAsync();
        Check("autoexec: um script que falha não impede os outros", rec.Ran.Count == 1 && rec.Ran[0] == "print('3')");
        rec.Ran.Clear(); vmAe.Settings.AutoExecEnabled = false;
        await vmAe.RunAutoExecAsync();
        Check("autoexec: chave geral desligada = nada roda", rec.Ran.Count == 0);
        vmAe.Settings.AutoExecEnabled = true; vmAe.IsAttached = false;
        await vmAe.RunAutoExecAsync();
        Check("autoexec: sem Attach não executa", rec.Ran.Count == 0);
        vmAe.Settings.AutoExecDisabled.Clear();
        typeof(MainViewModel).GetMethod("RefreshAutoExec", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vmAe, null);
        Check("autoexec: a página lista a pasta e HasAutoExecScripts acompanha", vmAe.AutoExecScripts.Count == 3 && vmAe.HasAutoExecScripts && !vmAe.NoAutoExecScripts);
        vmAe.AutoExecScripts[1].Enabled = false;
        Check("autoexec: desligar um item grava o nome nas configurações (e religar tira)", vmAe.Settings.AutoExecDisabled.SequenceEqual(["b-second.lua"]));
        vmAe.AutoExecScripts[1].Enabled = true;
        Check("autoexec: religar remove da lista de desligados", vmAe.Settings.AutoExecDisabled.Count == 0);
        Check("autoexec: 'Restaurar padrões' não religa scripts nem muda a chave geral",
            JsonSerializer.Serialize(new AppSettings()).Contains("\"AutoExecEnabled\": true") || JsonSerializer.Serialize(new AppSettings()).Contains("\"AutoExecEnabled\":true"));

        // ---------- exe único: recursos "plugin/<id>/<arquivo>" ----------
        bool Res(string n, out string id, out string f) => Services.Installer.TryParsePluginResource(n, out id, out f);
        Check("instalador: aceita plugin/<id>/<arquivo> de cada backend", Res("plugin/solara/Lazuli.Backend.Solara.dll", out var rid, out var rf) && rid == "solara" && rf == "Lazuli.Backend.Solara.dll"
            && Res("plugin/xeno/backend.json", out rid, out _) && rid == "xeno" && Res("plugin/madium/Lazuli.Backend.Madium.deps.json", out rid, out _) && rid == "madium");
        Check("instalador: recusa travessia, subpastas, id inválido e prefixo errado",
            !Res("plugin/../x/y.dll", out _, out _) && !Res("plugin/solara/../../evil.dll", out _, out _) && !Res("plugin/solara/sub/f.dll", out _, out _)
            && !Res("plugin/Bad Id/f.dll", out _, out _) && !Res("plugin/solara/", out _, out _) && !Res("outro/solara/x", out _, out _)
            && !Res("plugin/solara/a:b", out _, out _) && !Res("plugin/solara/a\\b", out _, out _) && !Res("plugin/solara/..", out _, out _));

        // ---------- o plugin Xeno de verdade (só existe no build do canal xeno) ----------
        var xenoDir = Path.Combine(AppContext.BaseDirectory, "backends");
        if (Directory.Exists(Path.Combine(xenoDir, "xeno")))
        {
            var dx = BackendCatalog.Discover(xenoDir);
            Check("xeno real: descoberto sem problemas", dx.Backends.Any(b => b.Manifest.Id == "xeno") && dx.Problems.Count == 0, string.Join("; ", dx.Problems.Select(p => p.Message)));
            var xe = dx.Backends.First(b => b.Manifest.Id == "xeno");
            Check("xeno real: integridade confere", Throws(() => BackendCatalog.VerifyIntegrity(xe)) is null);
            var lx = BackendCatalog.Load(xe);
            Check("xeno real: Info e capacidades", lx.Info is { Id: "xeno", RequiresAdmin: true } && lx.Info.Has(BackendCapabilities.KillTarget | BackendCapabilities.PerClientRun | BackendCapabilities.ListClients));
            var sx = lx.Factory.Create(new BackendContext(Path.GetFullPath(xe.Directory), Path.Combine(work, "data-xeno"), host));
            Check("xeno real: cria a sessão sem carregar o Xeno.dll", sx.StatusText.StartsWith("Xeno") && !sx.IsAttached);
        }
        else Console.WriteLine("SKIP  xeno real: build sem -p:Backend=xeno (sem backends\\xeno)");
    }

    /// <summary>Sessão que só registra o que foi executado (testes do Auto-execute).</summary>
    private sealed class RecordingSession : IRunSession
    {
        public List<string> Ran { get; } = [];
        public List<IReadOnlyCollection<int>?> Pids { get; } = [];
        public bool ThrowOnce;
        public string StatusText => "recording";
        public bool IsAttached => true;
#pragma warning disable CS0067
        public event Action<LogLine>? LogReceived;
#pragma warning restore CS0067
        public Task<IReadOnlyList<LogLine>> AttachAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LogLine>>([]);
        public void Detach() { }
        public Task<IReadOnlyList<LogLine>> RunAsync(string source, CancellationToken ct = default) => RunOnAsync(source, null, ct);
        public Task<IReadOnlyList<LogLine>> RunOnAsync(string source, IReadOnlyCollection<int>? pids, CancellationToken ct = default)
        {
            if (ThrowOnce && source.Contains("'1'")) { ThrowOnce = false; throw new InvalidOperationException("boom"); } // o primeiro script falha
            Ran.Add(source); Pids.Add(pids);
            return Task.FromResult<IReadOnlyList<LogLine>>([new(DateTime.Now, LogLevel.Success, "ok")]);
        }
    }
}
#endif