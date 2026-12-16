using System.IO.Compression;
using System.Net;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudInlet.Application;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.B2;
using CloudInlet.Core.Connectors;
using CloudInlet.Core.OneDrive;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;
using ExampleConnector;
using Fixture.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class ConnectorSystemTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CloudInlet-packs-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly VersionRange V1 = new("1.0.0", "2.0.0");
    private string PublicKey => Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());
    private string CatalogPath => Path.Combine(_root, "catalog.json");
    private ConnectorManager Manager() => new(Path.Combine(_root, "state", "Connectors"), new(new Uri(CatalogPath).AbsoluteUri, PublicKey));
    [TestInitialize] public void Initialize() => Directory.CreateDirectory(_root);
    [TestCleanup] public void Clean() { _key.Dispose(); Directory.Delete(_root, true); }

    private ConnectorOffer Pack<T>(string id, string version = "1.0.0", ConnectorDependency[]? deps = null,
        VersionRange? sdk = null, ECDsa? key = null, byte[]? logo = null) where T : new()
    {
        key ??= _key;
        var type = typeof(T);
        var file = Path.GetFileName(type.Assembly.Location);
        var bytes = File.ReadAllBytes(type.Assembly.Location);
        var m = new ConnectorManifest(1, id, id, "Fixture publisher", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
            version, sdk ?? V1, ["windows"], ["x64"], file, type.FullName!,
            new T() is IProviderConnector p ? p.Capabilities : 0, deps ?? [], "MIT", "README.md", "Fixture release",
            new() { [file] = Convert.ToHexString(SHA256.HashData(bytes)) }, typeof(IConnectorComponent).IsAssignableFrom(type) ? "component" : "provider")
        { LogoPng = logo };
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".cipack");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Add(string name, byte[] data) { using var s = zip.CreateEntry(name).Open(); s.Write(data); }
            var manifest = JsonSerializer.SerializeToUtf8Bytes(m, ConnectorFormat.Json);
            Add("manifest.json", manifest); Add("manifest.sig", key.SignData(manifest, HashAlgorithmName.SHA256)); Add(file, bytes);
        }
        return ConnectorManager.InspectLocal(path);
    }
    [TestMethod]
    [Timeout(120000)]
    public async Task NativeSignedThirdPartyConnectorSyncsWindowsChangesAcrossRestarts()
    {
        var manager=Manager();
        var pack=Pack<Fixture.Storage.FixtureWindowsConnector>("fixture.windows");
        await manager.InstallAsync(manager.Plan([pack.Manifest.Id],imports:[pack]));
        var state = new ClientStorage(Path.Combine(_root,"native-account"));
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"CloudInlet-native-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(local);
        var name=Path.Combine(local,"draft.txt");
        var selection=new TransferLocation(pack.Manifest.Id,"default","library","",Guid.NewGuid().ToString("N")+"/","Example storage");
        var registration=string.Empty;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(70));
        try
        {
            await File.WriteAllTextAsync(name,"first",timeout.Token);
            await using(var first=new ClientController(state,manageStartup:false,connectors:manager))
            {
                await first.AddConnectorRootAsync(local,selection,timeout.Token);
                var plan=first.ConnectorRoots.Single();
                registration=CloudInlet.Windows.CloudFiles.WindowsPlaceholderService.GetRegistrationId("connector-sync-v1|"+plan.Id,true);
                await first.SyncNowAsync();
                Assert.AreEqual(ClientState.UpToDate, first.Snapshot.State, first.Snapshot.Message +
                    Environment.NewLine + string.Join(Environment.NewLine, first.Activity.Select(evt =>
                        $"{evt.Kind} {evt.Path} {evt.Message}")));
            }
            await File.WriteAllTextAsync(name,"edited while closed",timeout.Token);
            await using(var reopened=new ClientController(state,manageStartup:false,connectors:manager))
            {
                await reopened.StartAsync();
                await reopened.SyncNowAsync();
                var session=(IWindowsSyncConnector)manager.Provider(pack.Manifest.Id).Open(new("default",new()));
                var store=(await session.OpenWindowsSyncAsync(selection,timeout.Token)).Store;
                var current=await store.GetCurrentObjectAsync("library",selection.Path+"draft.txt",timeout.Token);
                Assert.IsNotNull(current);
                Assert.AreEqual(19L,current.Size);
                await reopened.StopConnectorRootAsync(reopened.ConnectorRoots.Single().Id,timeout.Token);
                Assert.AreEqual(0,reopened.ConnectorRoots.Count);
                Assert.AreEqual("edited while closed",await File.ReadAllTextAsync(name,timeout.Token));
            }
        }
        finally
        {
            if(registration.Length>0 && global::Windows.Storage.Provider.StorageProviderSyncRootManager.GetCurrentSyncRoots().Any(r=>r.Id==registration))
                global::Windows.Storage.Provider.StorageProviderSyncRootManager.Unregister(registration);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(local,true);
        }
    }

    [TestMethod]
    public async Task PrivateConnectorArtworkIsAvailableFromTheSignedCatalogAndTheOfflineInstallation()
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aBZkAAAAASUVORK5CYII=");
        var offer = Pack<ExampleProvider>("example.readonly", logo: png);
        CollectionAssert.AreEqual(png, offer.Manifest.LogoPng);
        Catalog(offer);
        var manager = Manager();
        await manager.RefreshAsync();
        CollectionAssert.AreEqual(png, manager.Offers.Single().Manifest.LogoPng);
        await manager.InstallAsync(manager.Plan([offer.Manifest.Id]));
        File.Delete(CatalogPath);
        CollectionAssert.AreEqual(png, Manager().Snapshot.Installed[offer.Manifest.Id].Current.Manifest.LogoPng);
        var oversized = (byte[])png.Clone();
        oversized[16] = 1;
        Assert.ThrowsException<InvalidDataException>(() => (offer.Manifest with { LogoPng = oversized }).Validate());
        Assert.ThrowsException<InvalidDataException>(() => (offer.Manifest with { LogoPng = png[..^1] }).Validate());
    }

    private void Catalog(params ConnectorOffer[] offers)
    {
        var entries = offers.Select(o => new CatalogEntry(o.Manifest, o.Hash, [Path.GetFileName(new Uri(o.Locations[0]).LocalPath)], o.Store)).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ConnectorCatalog(1, entries), ConnectorFormat.Json);
        File.WriteAllBytes(CatalogPath, JsonSerializer.SerializeToUtf8Bytes(new SignedConnectorCatalog(PublicKey,
            Convert.ToBase64String(bytes), Convert.ToBase64String(_key.SignData(bytes, HashAlgorithmName.SHA256))), ConnectorFormat.Json));
    }
    private ConnectorDependency Dep(string id, bool optional = false) => new(id, ConnectorFormat.Fingerprint(PublicKey), V1, optional);
    [TestMethod]
    public async Task StoreDeliveryUsesTheSignedCatalogAndRejectsDifferentPackageBytes()
    {
        var provider = Pack<StorageComponent>("fixture.future") with { Store = new("9TEST0000001", "Fixture.Provider_0123456789abc") };
        Catalog(provider);
        var manager = Manager();
        await manager.RefreshAsync();
        var plan = manager.Plan(["fixture.future"]);
        Assert.AreEqual(provider.Store, plan.Ordered.Single().Store);
        var storePath = Path.Combine(_root, "store.cipack");
        File.Move(new Uri(provider.Locations.Single()).LocalPath, storePath);
        var other = Pack<StorageComponent>("fixture.other");
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => manager.InstallAsync(plan, storeFiles:
            new Dictionary<string, string> { [provider.Hash] = new Uri(other.Locations[0]).LocalPath }));
        Assert.AreEqual(0, manager.Snapshot.Installed.Count);
        await manager.InstallAsync(plan, storeFiles: new Dictionary<string, string> { [provider.Hash] = storePath });
        Assert.AreEqual(provider.Store, manager.Snapshot.Installed["fixture.future"].Current.Store);
        Catalog(other);
        await manager.RefreshAsync();
        var fromFeed = manager.Plan(["fixture.other"]);
        Assert.IsNull(fromFeed.Ordered.Single().Store);
        await manager.InstallAsync(fromFeed);
        Assert.AreEqual(2, manager.Snapshot.Installed.Count);
    }

    [TestMethod]
    public async Task SharedComponentResolvesBeforeProviderAndPreventsRemoval()
    {
        var component = Pack<StorageComponent>("fixture.shared");
        var provider = Pack<DependentProvider>("fixture.dependent", deps: [Dep("fixture.shared"), Dep("fixture.optional", true)]);
        Catalog(provider, component);
        var manager = Manager(); await manager.RefreshAsync();
        var plan = manager.Plan(["fixture.dependent"]);
        CollectionAssert.AreEqual(new[] { "fixture.shared", "fixture.dependent" }, plan.Ordered.Select(o => o.Manifest.Id).ToArray());
        Assert.IsTrue(plan.Notices.Single().Contains("fixture.optional"));
        await manager.InstallAsync(plan);
        var loaded = manager.Provider("fixture.dependent");
        Assert.AreNotEqual(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(loaded.GetType().Assembly));
        Assert.AreEqual("Root from shared component", (await loaded.Open(new("account", new())).GetRootsAsync("account", default)).Single().DisplayName);
        Assert.ThrowsException<InvalidOperationException>(() => manager.Change("fixture.shared", "uninstall"));
        manager.Change("fixture.dependent", "disable"); manager.Change("fixture.shared", "disable");
        Assert.ThrowsException<ConnectorUnavailableException>(() => manager.Provider("fixture.dependent"));
        var enable = manager.Plan(["fixture.dependent"]);
        Assert.AreEqual(3, enable.Notices.Count);
        await manager.InstallAsync(enable);
        Assert.IsNull(manager.Issue("fixture.dependent"));
    }

    [TestMethod]
    public void MissingCyclicConflictingPublisherAndSdkRejectedBeforeLoading()
    {
        var manager = Manager();
        var dep = Pack<DependentProvider>("fixture.dependent", deps: [Dep("fixture.shared")]);
        Assert.ThrowsException<InvalidDataException>(() => manager.Plan(["fixture.dependent"], imports: [dep]));
        var cycle = Pack<StorageComponent>("fixture.shared", deps: [Dep("fixture.dependent")]);
        StringAssert.Contains(Assert.ThrowsException<InvalidDataException>(() => manager.Plan(["fixture.dependent"], imports: [dep, cycle])).Message, "Circular");
        var wrong = Pack<StorageComponent>("fixture.shared", "2.0.0");
        Assert.ThrowsException<InvalidDataException>(() => manager.Plan(["fixture.dependent"], imports: [dep, wrong]));
        using var outsider = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var stolen = Pack<B2Connector>("b2", key: outsider);
        Assert.ThrowsException<InvalidDataException>(() => manager.Plan(["b2"], imports: [stolen]));
        var future = Pack<ExampleProvider>("example.readonly", sdk: new("2.0.0", "3.0.0"));
        StringAssert.Contains(Assert.ThrowsException<InvalidDataException>(() => manager.Plan(["example.readonly"], imports: [future])).Message, "SDK");
    }

    [TestMethod]
    public async Task UnknownCapabilitiesKeepOtherSignedCatalogEntriesUsable()
    {
        var current = Pack<ExampleProvider>("example.readonly");
        var future = Pack<DependentProvider>("fixture.future");
        var nextMajor = Pack<ExampleProvider>("example.readonly", "2.0.0", sdk: new("2.0.0", "3.0.0"));
        Catalog(current, future, nextMajor);
        var envelope = ConnectorFormat.Parse<SignedConnectorCatalog>(File.ReadAllBytes(CatalogPath));
        var payload = System.Text.Json.Nodes.JsonNode.Parse(Convert.FromBase64String(envelope.Payload))!;
        payload["packages"]![1]!["manifest"]!["capabilities"] = "Browse, FutureFeature";
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        File.WriteAllBytes(CatalogPath, JsonSerializer.SerializeToUtf8Bytes(envelope with { Payload = Convert.ToBase64String(bytes),
            Signature = Convert.ToBase64String(_key.SignData(bytes, HashAlgorithmName.SHA256)) }, ConnectorFormat.Json));
        var manager = Manager();
        await manager.RefreshAsync();
        StringAssert.Contains(Assert.ThrowsException<InvalidDataException>(() => manager.Plan(["fixture.future"])).Message, "Update CloudInlet");
        Assert.AreEqual(current.Hash, manager.Plan(["example.readonly"], update: true).Ordered.Single().Hash);
        await manager.InstallAsync(manager.Plan(["example.readonly"]));
        Assert.AreEqual("example.readonly", manager.Provider("example.readonly").Id);
        Assert.IsFalse(ConnectorFormat.ValidId("con.private"));
    }

    [TestMethod]
    public async Task UpdateInterruptionPreservesOldVersionAndRollbackAcrossRestart()
    {
        var manager = Manager(); var one = Pack<ExampleProvider>("example.readonly");
        await manager.InstallAsync(manager.Plan(["example.readonly"], imports: [one]));
        var loaded = manager.Provider("example.readonly");
        var two = Pack<ExampleProvider>("example.readonly", "1.1.0");
        var extra = Pack<StorageComponent>("fixture.shared");
        var plan = manager.Plan(["example.readonly", "fixture.shared"], true, [two, extra]);
        File.Delete(new Uri(extra.Locations[0]).LocalPath);
        await Assert.ThrowsExceptionAsync<FileNotFoundException>(() => manager.InstallAsync(plan));
        Assert.AreEqual(one.Hash, Manager().Snapshot.Installed["example.readonly"].Current.Hash);
        Assert.IsFalse(Manager().Snapshot.Installed.ContainsKey("fixture.shared"));
        var retry = manager.Plan(["example.readonly"], true, [two]);
        await manager.InstallAsync(retry);
        Assert.IsTrue(manager.NeedsRestart("example.readonly")); Assert.AreSame(loaded, manager.Provider("example.readonly"));
        var reopened = Manager();
        Assert.IsFalse(reopened.NeedsRestart("example.readonly")); Assert.AreEqual(two.Hash, reopened.Snapshot.Installed["example.readonly"].Current.Hash);
        reopened.Change("example.readonly", "rollback");
        Assert.AreEqual(one.Hash, Manager().Snapshot.Installed["example.readonly"].Current.Hash);
        reopened.Change("example.readonly", "uninstall");
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var changed = Pack<ExampleProvider>("example.readonly", "1.2.0", key: other);
        Assert.ThrowsException<InvalidDataException>(() => reopened.Plan(["example.readonly"], true, [changed]));
    }

    [DataTestMethod]
    [DataRow("signature")] [DataRow("payload")] [DataRow("outside")] [DataRow("missing")] [DataRow("duplicate")]
    public void InvalidArchivesRejected(string change)
    {
        var p = Pack<ExampleProvider>("example.readonly"); var path = new Uri(p.Locations.Single()).LocalPath;
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            if (change == "outside") zip.CreateEntry("../other.dll");
            if (change == "duplicate") zip.CreateEntry("MANIFEST.JSON");
            if (change == "missing") zip.GetEntry(p.Manifest.Assembly)!.Delete();
            if (change is "signature" or "payload")
            {
                var entry = zip.GetEntry(change == "signature" ? "manifest.sig" : p.Manifest.Assembly)!;
                using var stream = entry.Open(); var first = stream.ReadByte(); stream.Position = 0; stream.WriteByte((byte)(first ^ 255));
            }
        }
        Assert.ThrowsException<InvalidDataException>(() => ConnectorPackage.Inspect(path));
    }

    [TestMethod]
    public async Task FreshProfilesAcquireOnlyReviewedProvidersAndRemoveCodeIndependently()
    {
        var b2 = Pack<B2Connector>("b2");
        var drive = Pack<OneDriveConnector>("onedrive");
        Catalog(b2, drive);
        foreach (var profile in new[] { "Exe", "Msi", "Portable", "MsixLocalState" })
        {
            var root = Path.Combine(_root, profile, "ProviderPacks");
            var manager = new ConnectorManager(root, new(new Uri(CatalogPath).AbsoluteUri, PublicKey));
            Assert.AreEqual(0, manager.Snapshot.Installed.Count);
            await manager.RefreshAsync();
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "packages")));
            await manager.InstallAsync(manager.Plan(["b2"]));
            Assert.AreEqual("b2", manager.Provider("b2").Id);
            Assert.AreEqual(1, Directory.GetFiles(Path.Combine(root, "packages")).Length);
            Assert.IsNotNull(manager.Issue("onedrive"));
            manager.Change("b2", "disable"); manager.Change("b2", "enable");
            manager.Change("b2", "uninstall");
            Assert.AreEqual(0, manager.Snapshot.Installed.Count);
            Assert.AreEqual(0, Directory.GetFiles(Path.Combine(root, "packages")).Length);
        }
    }
    [TestMethod]
    public async Task ServiceChoicesFollowInstalledProvidersAndTransferCapabilities()
    {
        var manager = Manager();
        var readOnly = Pack<ExampleProvider>("example.readonly");
        var shared = Pack<StorageComponent>("fixture.shared");
        var b2 = Pack<B2Connector>("b2", deps: [Dep("fixture.shared")]);
        var drive = Pack<OneDriveConnector>("onedrive");
        Catalog(b2, drive, readOnly, shared);
        await manager.RefreshAsync();
        Assert.AreEqual(0, manager.AvailableProviders().Length);
        await manager.InstallAsync(manager.Plan(["example.readonly", "b2"]));
        CollectionAssert.AreEquivalent(new[] { "example.readonly", "b2" }, manager.AvailableProviders(ConnectorCapabilities.Read).Select(p => p.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "b2" }, manager.AvailableProviders(ConnectorCapabilities.Write | ConnectorCapabilities.Verify).Select(p => p.Id).ToArray());
        manager.Change("b2", "disable");
        Assert.AreEqual("example.readonly", manager.AvailableProviders().Single().Id);
        manager.Change("b2", "enable");
        var dependencyBytes = Path.Combine(_root, "state", "Connectors", "packages", shared.Hash + ".cipack");
        File.Delete(dependencyBytes);
        Assert.AreEqual("example.readonly", manager.AvailableProviders().Single().Id);
        manager.Change("example.readonly", "uninstall");
        Assert.AreEqual(0, manager.AvailableProviders().Length);
    }

    [TestMethod]
    public async Task ConfiguredSyncRootPreventsDisablingOrRemovingItsProvider()
    {
        var manager = Manager();
        var pack = Pack<B2Connector>("b2");
        await manager.InstallAsync(manager.Plan(["b2"], imports: [pack]));
        var storage = new ClientStorage(Path.Combine(_root, "saved-account"));
        var root = Path.Combine(_root, "backup");
        storage.SaveSettings(new()
        {
            KeyId = "fixture-key", AccountId = "account", BucketId = "bucket", BucketName = "bucket",
            RootPath = root, RootBindings = [new(root, new string('A', 24), false, "account", "bucket", "")]
        });
        var settingsFile = Path.Combine(storage.DirectoryPath, "settings.json");
        var saved = File.ReadAllBytes(settingsFile);
        await using var controller = new ClientController(storage, _ => Assert.Fail("Unexpected root removal"), false, _ => null, manager);
        foreach (var action in new[] { "disable", "uninstall" })
            StringAssert.Contains(Assert.ThrowsException<InvalidOperationException>(() => controller.ChangeConnector("b2", action)).Message, "sync root");
        CollectionAssert.AreEqual(saved, File.ReadAllBytes(settingsFile));
        Assert.IsTrue(manager.Snapshot.Installed["b2"].Enabled);
    }

    [TestMethod]
    public async Task PrivatePackageCopiesThroughControllerAndUninstallRetainsAccountsAndJournal()
    {
        var manager = Manager(); var p = Pack<ExampleProvider>("example.readonly");
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        var account = new ClientStorage.OneDriveConnection("retained", "Existing account", Guid.NewGuid().ToString(), "common", new("fake", "fake", DateTimeOffset.UnixEpoch, "scope"));
        storage.SaveOneDriveConnections([account]);
        var vault = Path.Combine(storage.DirectoryPath, "onedrive.dpapi");
        var before = File.ReadAllBytes(vault);
        await manager.InstallAsync(manager.Plan(["example.readonly"], imports: [p]));
        var dest = Path.Combine(_root, "destination"); Directory.CreateDirectory(dest);
        string id;
        await using (var c = new ClientController(storage, _ => Assert.Fail("Unexpected root change"), false, _ => null, manager))
        {
            var source = (await c.CustomRootsAsync(p.Manifest.Id, "default", default)).Single();
            var target = LocalTransferEndpoint.ForFolder(dest);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => c.StartCloudTransferAsync(source, target, TransferOperation.Move, TransferConflictPolicy.Fail, []));
            id = await c.StartCloudTransferAsync(source, target, TransferOperation.Copy, TransferConflictPolicy.Fail, []);
            await c.WaitForCloudTransferAsync(id);
            Assert.AreEqual("Hello from a private CloudInlet connector!\n", File.ReadAllText(Path.Combine(dest, "welcome.txt")));
            c.ChangeConnector(p.Manifest.Id, "uninstall");
            CollectionAssert.AreEqual(new[] { "onedrive" }, c.RequiredConnectors());
        }
        await using var reboot = new ClientController(storage, _ => Assert.Fail(), false, _ => null, Manager());
        Assert.AreEqual(TransferJobState.Completed, reboot.CloudTransferJobs.Single(j => j.Plan.Id == id).State);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(vault));
    }

    [TestMethod]
    [Timeout(90000)]
    public async Task NativeDriveReconnectsPrivateConnectorWithoutCreatingABackup()
    {
        var manager = Manager();
        var pack = Pack<ExampleProvider>("example.readonly");
        await manager.InstallAsync(manager.Plan(["example.readonly"], imports: [pack]));
        var storage = new ClientStorage(Path.Combine(_root, "drive-state"));
        var bytes = "Hello from a private CloudInlet connector!\n";
        char letter;
        const string driveName = "Studio photos";
        static void CheckExplorerName(char drive)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
            string display = shell.NameSpace(17).ParseName(drive + ":").Name;
            Assert.IsTrue(display.Contains(driveName) && !display.Contains("CloudInlet-") && !display.Contains("127.0.0.1"),
                "This PC must show the saved name without the private WebDAV path.");
        }
        await using (var first = new ClientController(storage, _ => Assert.Fail(), false, _ => null, manager))
        {
            var source = (await first.CustomRootsAsync(pack.Manifest.Id, "default", default)).Single();
            letter = first.FreeDriveLetters().Last();
            await first.MountDriveAsync(letter, source, default, label: driveName);
            CheckExplorerName(letter);
            Assert.IsFalse(first.VirtualDrives.Single().Writable);
            Assert.IsTrue(await first.IsDriveConnectedAsync(letter, default));
            StringAssert.Contains(first.ConnectorInUse(pack.Manifest.Id), "Eject");
            Assert.AreEqual(bytes, File.ReadAllText(letter + @":\welcome.txt"));
            Assert.IsFalse(first.Settings.IsConfigured);
            Assert.AreEqual(0, first.ConnectorRoots.Count);
        }
        Assert.IsTrue(CloudInlet.Windows.Drives.DriveRuntime.IsAvailable(letter));
        // A different user-selected mapping may occupy this letter at the next launch.
        var otherStorage = new ClientStorage(Path.Combine(_root, "other-drive-state"));
        await using (var other = new ClientController(otherStorage, _ => Assert.Fail(), false, _ => null, manager))
        {
            var source = (await other.CustomRootsAsync(pack.Manifest.Id, "default", default)).Single();
            await other.MountDriveAsync(letter, source, default);
            await using var blocked = new ClientController(storage, _ => Assert.Fail(), false, _ => null, manager);
            await blocked.StartAsync();
            Assert.IsTrue(SpinWait.SpinUntil(() => !blocked.VirtualDrives.Single().Connecting, TimeSpan.FromSeconds(20)));
            StringAssert.Contains(blocked.VirtualDrives.Single().Issue, "Letter in use");
            Assert.IsFalse(await blocked.IsDriveConnectedAsync(letter, default));
            Assert.IsTrue(await other.IsDriveConnectedAsync(letter, default));
            await other.EjectDriveAsync(letter);
            await blocked.RetryDriveAsync(letter, default);
            CheckExplorerName(letter);
            Assert.IsTrue(await blocked.IsDriveConnectedAsync(letter, default));
        }
        await using (var next = new ClientController(storage, _ => Assert.Fail(), false, _ => null, manager))
        {
            await next.StartAsync();
            Assert.IsTrue(SpinWait.SpinUntil(() => !next.VirtualDrives.Single().Connecting, TimeSpan.FromSeconds(20)));
            Assert.IsNull(next.VirtualDrives.Single().Issue);
            Assert.AreEqual(driveName, next.VirtualDrives.Single().Label);
            CheckExplorerName(letter);
            Assert.AreEqual(bytes, File.ReadAllText(letter + @":\welcome.txt"));
            await next.EjectDriveAsync(letter);
            Assert.AreEqual(0, next.VirtualDrives.Length);
            Assert.IsNull(next.ConnectorInUse(pack.Manifest.Id));
        }
        await using var last = new ClientController(storage, _ => Assert.Fail(), false, _ => null, manager);
        Assert.AreEqual(0, last.VirtualDrives.Length);
        Assert.IsTrue(CloudInlet.Windows.Drives.DriveRuntime.IsAvailable(letter));
    }

    [TestMethod]
    public async Task PrivateAccountVaultSurvivesUninstallAndReinstallation()
    {
        var manager = Manager();
        var shared = Pack<StorageComponent>("fixture.shared");
        var provider = Pack<DependentProvider>("fixture.dependent", deps: [Dep("fixture.shared")]);
        var plan = manager.Plan(["fixture.dependent"], imports: [provider, shared]);
        await manager.InstallAsync(plan);
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        await using var controller = new ClientController(storage, _ => Assert.Fail(), false, _ => null, manager);
        const string secret = "private-fixture-secret";
        await controller.ConnectCustomAccountAsync("fixture.dependent", new Dictionary<string, string> { ["key"] = secret }, default);
        var account = controller.CustomAccounts("fixture.dependent").Single();
        Assert.AreEqual("test-account", account.Id);
        var vault = Path.Combine(storage.DirectoryPath, "ConnectorAccounts", "fixture.dependent.dpapi");
        var encrypted = File.ReadAllBytes(vault);
        Assert.IsFalse(Encoding.UTF8.GetString(encrypted).Contains(secret));
        Assert.AreEqual("test-account", (await controller.CustomRootsAsync("fixture.dependent", account.Id, default)).Single().AccountId);
        controller.ChangeConnector("fixture.dependent", "uninstall");
        Assert.IsFalse(File.Exists(Path.Combine(storage.DirectoryPath, "Connectors", "packages", provider.Hash + ".cipack")));
        CollectionAssert.Contains(controller.RequiredConnectors(), "fixture.dependent");
        await manager.InstallAsync(plan);
        CollectionAssert.AreEqual(encrypted, File.ReadAllBytes(vault));
        Assert.AreEqual(account, controller.CustomAccounts("fixture.dependent").Single());
    }

    [TestMethod]
    public async Task SignedCatalogPinsSourceAndRejectsTamperedUpdateMetadata()
    {
        var manager = Manager(); var p = Pack<ExampleProvider>("example.readonly"); Catalog(p); await manager.RefreshAsync();
        await manager.InstallAsync(manager.Plan(["example.readonly"]));
        var update = Pack<ExampleProvider>("example.readonly", "1.1.0");
        Assert.ThrowsException<InvalidDataException>(() => manager.Plan(["example.readonly"], true, [update]));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => manager.InstallAsync(new([update], [])));
        var envelope = ConnectorFormat.Parse<SignedConnectorCatalog>(File.ReadAllBytes(CatalogPath));
        File.WriteAllBytes(CatalogPath, JsonSerializer.SerializeToUtf8Bytes(envelope with { Signature = Convert.ToBase64String(new byte[64]) }, ConnectorFormat.Json));
        await Assert.ThrowsExceptionAsync<IOException>(() => manager.RefreshAsync());
        Assert.AreEqual(0, manager.Offers.Length);
        Assert.AreEqual(p.Hash, manager.Snapshot.Installed["example.readonly"].Current.Hash);
    }

    [TestMethod]
    public async Task InterruptedJobWaitsAcrossRestartsAndResumesAfterInstallation()
    {
        var manager = Manager();
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        storage.SaveCredentials(new("retained-key", "retained-secret"));
        var vault = Path.Combine(storage.DirectoryPath, "credentials.dpapi");
        var original = File.ReadAllBytes(vault);
        var dest = Path.Combine(_root, "recovered"); Directory.CreateDirectory(dest);
        var plan = new TransferJobPlan(Guid.NewGuid().ToString("N"), new("example.readonly", "default", "samples", "root", "", "Samples"),
            LocalTransferEndpoint.ForFolder(dest), TransferOperation.Copy, TransferConflictPolicy.Fail, [], DateTimeOffset.UtcNow);
        using (var journal = new TransferJobJournal(Path.Combine(storage.DirectoryPath, "CloudTransfers", "jobs.sqlite"), new TestProtector())) journal.Create(plan);
        async Task Wait(Func<bool> ready)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!ready()) await Task.Delay(20, timeout.Token);
        }
        await using (var first = new ClientController(storage, _ => Assert.Fail(), false, _ => null, manager))
        {
            await first.StartAsync();
            await Wait(() => first.CloudTransferJobs.Single().Error?.Contains("Install required connectors") == true);
            Assert.AreEqual(0, Directory.GetFiles(dest).Length);
        }
        var pack = Pack<ExampleProvider>("example.readonly");
        await manager.InstallAsync(manager.Plan(["example.readonly"], imports: [pack]));
        await using var restart = new ClientController(storage, _ => Assert.Fail(), false, _ => null, Manager());
        await restart.StartAsync();
        await Wait(() => restart.CloudTransferJobs.Single().State == TransferJobState.Completed);
        Assert.IsTrue(File.Exists(Path.Combine(dest, "welcome.txt")));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(vault));
    }

    [TestMethod]
    public async Task AutomaticUpdateHonorsGlobalAndIndividualPreferences()
    {
        var manager = Manager(); var old = Pack<ExampleProvider>("example.readonly"); Catalog(old);
        await manager.RefreshAsync(); await manager.InstallAsync(manager.Plan(["example.readonly"]));
        var update = Pack<ExampleProvider>("example.readonly", "1.1.0"); Catalog(update);
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        await using var controller = new ClientController(storage, _ => Assert.Fail(), false, _ => null, manager);
        await controller.CheckAutomaticConnectorsAsync(default);
        Assert.AreEqual(old.Hash, manager.Snapshot.Installed["example.readonly"].Current.Hash);
        CollectionAssert.Contains(controller.AvailableConnectorUpdates(false), "example.readonly");
        manager.SetAutomatic(true); manager.Change("example.readonly", "automatic");
        await controller.CheckAutomaticConnectorsAsync(default);
        Assert.AreEqual(old.Hash, manager.Snapshot.Installed["example.readonly"].Current.Hash);
        manager.Change("example.readonly", "automatic");
        await controller.CheckAutomaticConnectorsAsync(default);
        Assert.AreEqual(update.Hash, manager.Snapshot.Installed["example.readonly"].Current.Hash);
    }

    [TestMethod]
    public async Task LoadedOneDriveSourceAndB2DestinationCompleteVerifiedStreamingJob()
    {
        var manager = Manager();
        var sourcePack = Pack<OneDriveConnector>("onedrive"); var destPack = Pack<B2Connector>("b2");
        Catalog(sourcePack, destPack); await manager.RefreshAsync();
        await manager.InstallAsync(manager.Plan(["onedrive", "b2"]));
        using var server = new B2TransferEndpointTests.Server();
        var bandwidth = new TransferBandwidthBudget();
        using var b2 = (IBackupSession)manager.Provider("b2").Open(new ConnectorContext("account", bandwidth) { CreateHttpHandler = () => new B2TransferEndpointTests.Handler(server) });
        await b2.ConnectAsync(new("test-key", "test-secret"));
        var graph = new GraphFixture();
        var session = manager.Provider("onedrive").Open(new ConnectorContext("drive-account", bandwidth,
            JsonSerializer.Serialize(new OneDriveTokenSet("fixture-access", "fixture-refresh", DateTimeOffset.UtcNow.AddDays(1), "scope")),
            Options: new Dictionary<string, string> { ["clientId"] = Guid.NewGuid().ToString(), ["tenant"] = "common" })
            { CreateHttpHandler = () => graph });
        var source = new TransferLocation("onedrive", "drive-account", "drive", "root", "", "Source");
        var dest = new TransferLocation("b2", "account", "bucket", "", "dest", "Destination");
        var plan = new TransferJobPlan(Guid.NewGuid().ToString("N"), source, dest, TransferOperation.Copy, TransferConflictPolicy.Fail, [], DateTimeOffset.UtcNow);
        await using var engine = new TransferJobEngine(new TransferJobJournal(Path.Combine(_root, "jobs.sqlite"), new TestProtector()),
            loc => (loc.Provider == "b2" ? (IConnectorSession)b2 : session).OpenEndpoint(loc));
        await engine.CreateAsync(plan); await engine.RunAsync(plan.Id);
        var job = engine.Snapshots().Single();
        Assert.AreEqual(TransferJobState.Completed, job.State, job.Error + string.Join(" ", job.Items.Select(i => i.Error)));
        Assert.AreEqual(1L, job.CompletedFiles); Assert.AreEqual(1, server.UploadCalls);
        Assert.IsTrue(graph.Ranges > 0); Assert.AreEqual(0, server.DeleteCalls);
        Assert.AreEqual(graph.Hash, JsonSerializer.SerializeToElement(server.Files.Values.Single()).GetProperty("contentSha1").GetString());
    }
    [DataTestMethod]
    [DataRow("account", "bucket", "drafts/", "Drafts/", TransferOperation.Copy)]
    [DataRow("account", "archive", "", "", TransferOperation.Copy)]
    [DataRow("account", "archive", "drafts/", "", TransferOperation.Move)]
    [DataRow("account", "archive", "", "photos/", TransferOperation.Move)]
    [DataRow("other", "bucket", "", "", TransferOperation.Move)]
    public async Task B2PairsUseTheInstalledPackAndSharedJobEngine(string targetAccount, string targetBucket,
        string sourcePrefix, string destinationPrefix, TransferOperation operation)
    {
        var manager = Manager();
        var pack = Pack<B2Connector>("b2", "1.0.2", sdk: new("1.1.0", "2.0.0"));
        await manager.InstallAsync(manager.Plan(["b2"], imports: [pack]));
        using var original = new B2TransferEndpointTests.Server("account", "bucket", "archive");
        using var other = new B2TransferEndpointTests.Server("other", "bucket");
        var target = targetAccount == "account" ? original : other;
        var accounts = new Dictionary<string, B2TransferEndpointTests.Server> { ["account"] = original, ["other"] = other };
        const string relative = "nested/file.bin";
        var hash = B2TransferEndpointTests.Server.Digest(65536);
        original.Seed("source-version", "bucket", sourcePrefix + relative, 65536, hash);
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        await using var controller = new ClientController(storage, _ => Assert.Fail("Unexpected Windows backup change"), false,
            _ => null, manager, () => new B2AccountTransport(accounts));
        foreach (var account in new[] { "account", targetAccount }.Distinct())
            await controller.ConnectCustomAccountAsync("b2", new Dictionary<string,string> { ["name"] = account, ["keyId"] = account, ["applicationKey"] = "fixture" }, default);
        var connected = controller.CustomAccounts("b2").ToDictionary(account => account.Name, account => account.Id);
        var origin = (await controller.GetTransferRootsAsync("b2", connected["account"], default)).Single(r => r.ContainerId == "bucket");
        var to = (await controller.GetTransferRootsAsync("b2", connected[targetAccount], default)).Single(r => r.ContainerId == targetBucket);
        if (sourcePrefix.Length > 0)
        {
            var folder = (await controller.BrowseTransferFoldersAsync(origin)).Folders.Single(f => f.Path == sourcePrefix);
            origin = origin with { FolderId = folder.Id, Path = folder.Path };
        }
        to = to with { FolderId = destinationPrefix, Path = destinationPrefix };
        if (target == original && origin.ContainerId == to.ContainerId)
        {
            foreach (var overlap in new[] { origin, origin with { Path = "", FolderId = "" } })
                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => controller.StartCloudTransferAsync(origin, overlap, operation, TransferConflictPolicy.Fail, []));
            Assert.AreEqual(0, controller.CloudTransferJobs.Count);
        }
        var id = await controller.StartCloudTransferAsync(origin, to, operation, TransferConflictPolicy.Fail, []);
        await controller.WaitForCloudTransferAsync(id).WaitAsync(TimeSpan.FromSeconds(20));
        var copy = target.Files.Where(p => p.Key != "source-version").Select(p => JsonSerializer.SerializeToElement(p.Value)).Single();
        Assert.AreEqual(destinationPrefix + relative, copy.GetProperty("fileName").GetString());
        Assert.AreEqual(hash, copy.GetProperty("contentSha1").GetString());
        Assert.AreEqual(targetBucket, copy.GetProperty("bucketId").GetString());
        Assert.AreEqual(operation == TransferOperation.Copy, original.Files.ContainsKey("source-version"));
        Assert.AreEqual(target == original ? 1 : 0, target.CopyCalls);
        Assert.AreEqual(target == original ? 0 : 1, original.DownloadCalls);
        Assert.AreEqual(target == original ? 0 : 1, target.UploadCalls);
        if (target == original) Assert.AreEqual("preserved", copy.GetProperty("fileInfo").GetProperty("test_label").GetString());
        Assert.IsFalse(controller.Settings.IsConfigured);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TwoB2KeysShareOverlapProtectionAndRespectTheReceivingKeysReadScope(bool restrictDestination)
    {
        var manager = Manager();
        await manager.InstallAsync(manager.Plan(["b2"], imports: [Pack<B2Connector>("b2")]));
        using var server = new B2TransferEndpointTests.Server();
        if (restrictDestination) server.KeyPrefixes["receiving-key"] = "dest/";
        server.Seed("original", "bucket", "origin/file.bin", 123, B2TransferEndpointTests.Server.Digest(123));
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        await using var controller = new ClientController(storage, _ => Assert.Fail(), false, _ => null, manager,
            () => new B2TransferEndpointTests.Handler(server));
        foreach (var key in new[] { "origin-key", "receiving-key" })
            await controller.ConnectCustomAccountAsync("b2", new Dictionary<string, string>
                { ["name"] = key, ["keyId"] = key, ["applicationKey"] = "fixture" }, default);
        var connections = controller.CustomAccounts("b2").ToDictionary(a => a.Name, a => a.Id);
        Assert.AreNotEqual(connections["origin-key"], connections["receiving-key"]);
        var root = (await controller.GetTransferRootsAsync("b2", connections["origin-key"], default)).Single();
        var targetRoot = (await controller.GetTransferRootsAsync("b2", connections["receiving-key"], default)).Single();
        var destination = targetRoot with { Path = "dest/" };
        var job = await controller.StartCloudTransferAsync(root, destination, TransferOperation.Copy, TransferConflictPolicy.Fail, []);
        await controller.WaitForCloudTransferAsync(job).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.AreEqual(TransferJobState.Completed, controller.CloudTransferJobs.Single().State);
        Assert.AreEqual(restrictDestination ? 0 : 1, server.CopyCalls);
        Assert.AreEqual(restrictDestination ? 1 : 0, server.DownloadCalls);
        Assert.AreEqual(restrictDestination ? 1 : 0, server.UploadCalls);
    }

    [DataTestMethod]
    [DataRow(false, TransferOperation.Copy)]
    [DataRow(true, TransferOperation.Copy)]
    [DataRow(false, TransferOperation.Move)]
    [DataRow(true, TransferOperation.Move)]
    public async Task BucketRootToChildUsesAFrozenInventory(bool includeDestination, TransferOperation operation)
    {
        var manager = Manager();
        await manager.InstallAsync(manager.Plan(["b2"], imports: [Pack<B2Connector>("b2")]));
        using var server = new B2TransferEndpointTests.Server();
        var hash = B2TransferEndpointTests.Server.Digest(8);
        server.Seed("outside", "bucket", "report.bin", 8, hash);
        server.Seed("inside", "bucket", "archive/existing.bin", 8, hash);
        server.Seed("sibling", "bucket", "archive-old/file.bin", 8, hash);
        server.Seed("empty-folder", "bucket", "empty/", 0, B2TransferEndpointTests.Server.Digest(0));
        await using var controller = new ClientController(new ClientStorage(Path.Combine(_root, "state")), _ => Assert.Fail(), false,
            _ => null, manager, () => new B2TransferEndpointTests.Handler(server));
        await controller.ConnectCustomAccountAsync("b2", new Dictionary<string, string> { ["keyId"] = "key", ["applicationKey"] = "fixture" }, default);
        var root = (await controller.GetTransferRootsAsync("b2", controller.CustomAccounts("b2").Single().Id, default)).First(r => r.ContainerId == "bucket");
        var destination = root with { Path = "archive/", FolderId = "archive/" };
        var id = await controller.StartCloudTransferAsync(root, destination, operation, TransferConflictPolicy.Fail, [], includeDestinationContents: includeDestination);
        await controller.WaitForCloudTransferAsync(id).WaitAsync(TimeSpan.FromSeconds(15));
        var names = server.Files.Values.Select(v => JsonSerializer.SerializeToElement(v).GetProperty("fileName").GetString()!).ToArray();
        CollectionAssert.Contains(names, "archive/report.bin");
        CollectionAssert.Contains(names, "archive/archive-old/file.bin");
        Assert.IsTrue(server.Files.ContainsKey("inside"), "The existing destination file must retain its identity.");
        Assert.AreEqual(TransferJobState.Completed, controller.CloudTransferJobs.Single().State);
        Assert.AreEqual(operation == TransferOperation.Copy && includeDestination, names.Any(n => n.StartsWith("archive/archive/", StringComparison.Ordinal)));
        Assert.IsFalse(names.Any(n => n.StartsWith("archive/archive/archive/", StringComparison.Ordinal)));
        Assert.AreEqual(operation == TransferOperation.Copy, server.Files.ContainsKey("outside"));
        CollectionAssert.Contains(names, "archive/empty/");
        Assert.AreEqual(operation == TransferOperation.Copy, server.Files.ContainsKey("sibling"));
        Assert.AreEqual(operation == TransferOperation.Copy, server.Files.ContainsKey("empty-folder"));
    }

    [TestMethod]
    public async Task EachSavedBackupAccountOpensOnlyItsOwnB2RootsWithItsStableId()
    {
        var manager = Manager();
        var pack = Pack<B2Connector>("b2", "1.0.4");
        await manager.InstallAsync(manager.Plan(["b2"], imports: [pack]));
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        var alias = Guid.NewGuid().ToString("N");
        var second = new ClientStorage(Path.Combine(storage.DirectoryPath, "BackupAccounts", alias));
        var settings = new AppSettings { KeyId = "first-key", AccountId = "first", BucketId = "home", BucketName = "home",
            RootPath = Path.Combine(_root, "first") };
        storage.SaveSettings(settings); storage.SaveCredentials(new("first-key", "fixture"));
        second.SaveSettings(settings with { KeyId = "second-key", AccountId = "second", BucketId = "work", BucketName = "work", RootPath = Path.Combine(_root, "second") });
        second.SaveCredentials(new("second-key", "fixture"));
        using var home = new B2TransferEndpointTests.Server("first", "home");
        using var work = new B2TransferEndpointTests.Server("second", "work");
        var endpoints = new Dictionary<string, B2TransferEndpointTests.Server> { ["first-key"] = home, ["second-key"] = work };
        await using var host = new ClientController(storage, manageStartup: false, connectors: manager,
            connectorTransport: () => new B2AccountTransport(endpoints));
        var personal = (await host.GetTransferRootsAsync("b2", "first", default)).Single();
        var business = (await host.GetTransferRootsAsync("b2", alias, default)).Single();
        Assert.AreEqual(("first", "home"), (personal.AccountId, personal.ContainerId));
        Assert.AreEqual((alias, "work"), (business.AccountId, business.ContainerId));
        Assert.AreEqual("work", host.FindBackupProfile(alias)!.Settings.BucketId);
    }

    [TestMethod]
    public async Task TransferOnlyKeyRotationKeepsTheSavedAccountAndRejectsAnotherBucketOwner()
    {
        var manager = Manager();
        await manager.InstallAsync(manager.Plan(["b2"], imports: [Pack<B2Connector>("b2", "1.0.4")]));
        using var first = new B2TransferEndpointTests.Server("first", "bucket");
        using var second = new B2TransferEndpointTests.Server("second", "other");
        var accounts = new Dictionary<string, B2TransferEndpointTests.Server> { ["old"] = first, ["new"] = first, ["other"] = second };
        await using var host = new ClientController(new ClientStorage(Path.Combine(_root, "state")), manageStartup: false,
            connectors: manager, connectorTransport: () => new B2AccountTransport(accounts));
        await host.SaveB2TransferAccountAsync(null, "old", "fixture", default);
        var id = host.CustomAccounts("b2").Single().Id;
        Assert.AreEqual("bucket", host.SavedB2BucketName(id));
        Assert.AreEqual("bucket", host.CustomAccounts("b2").Single().Name);
        await host.UpdateAccountLabelAsync("b2", id, "My photos", true);
        var drive = new TransferLocation("b2", id, "bucket", "", "", "old name");
        Assert.AreEqual("My photos", host.DriveDisplayLabel(drive));
        Assert.AreEqual("Archive", host.DriveDisplayLabel(drive, "Archive"));
        await host.SaveB2TransferAccountAsync(id, "new", "fixture", default);
        await Assert.ThrowsExceptionAsync<IOException>(() => host.SaveB2TransferAccountAsync(id, "other", "fixture", default));
        Assert.AreEqual(id, host.CustomAccounts("b2").Single().Id);
        Assert.AreEqual("My photos", host.AccountLabel("b2", id, ""));
        Assert.AreEqual("bucket", (await host.GetTransferRootsAsync("b2", id, default)).Single().ContainerId);
        Assert.IsFalse(host.Settings.IsConfigured);
    }

    [TestMethod]
    public async Task ExistingUnsyncedAccountShowsItsSavedDriveWithoutReconnecting()
    {
        var manager = Manager();
        await manager.InstallAsync(manager.Plan(["b2"], imports: [Pack<B2Connector>("b2", "1.0.4")]));
        using var server = new B2TransferEndpointTests.Server("original-id", "personal-photos");
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        string id;
        await using (var host = new ClientController(storage, manageStartup: false,
            connectors: manager, connectorTransport: () => new B2TransferEndpointTests.Handler(server)))
        {
            await host.ConnectCustomAccountAsync("b2", new Dictionary<string, string>
                { ["keyId"] = "fixture-123456", ["applicationKey"] = "fixture" }, default);
            (id, var name) = host.CustomAccounts("b2").Single();
            Assert.AreEqual("Key ending in 123456", name);
            var location = (await host.GetTransferRootsAsync("b2", id, default)).Single();
            ClientController.WriteDrivePlans(Path.Combine(storage.DirectoryPath, "virtual-drives.dat"), [new('X', location, false)]);
        }
        await using var offline = new ClientController(storage, manageStartup: false, connectors: manager,
            connectorTransport: () => throw new AssertFailedException("Names must be available offline."));
        Assert.AreEqual((id, "personal-photos · …123456"), offline.CustomAccounts("b2").Single());
        Assert.AreEqual("", offline.SavedB2BucketName(id), "A previous mount does not establish a default bucket.");
    }

    [TestMethod]
    public async Task UnsyncedBucketIsValidatedAndRememberedWithoutRestrictingOtherDriveRoots()
    {
        var manager = Manager();
        await manager.InstallAsync(manager.Plan(["b2"], imports: [Pack<B2Connector>("b2", "1.0.4")]));
        using var server = new B2TransferEndpointTests.Server("first", "work", "home");
        var accounts = new Dictionary<string, B2TransferEndpointTests.Server> { ["test"] = server };
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        ClientController Open() => new(storage, manageStartup: false, connectors: manager,
            connectorTransport: () => new B2AccountTransport(accounts));
        string id;
        await using (var host = Open())
        {
            await Assert.ThrowsExceptionAsync<IOException>(() => host.SaveB2TransferAccountAsync(null, "test", "fixture", default, "unknown"));
            Assert.AreEqual(0, host.CustomAccounts("b2").Count);
            await host.SaveB2TransferAccountAsync(null, "test", "fixture", default);
            (id, var label) = host.CustomAccounts("b2").Single();
            Assert.AreEqual("work, home", label);
            Assert.AreEqual("", host.SavedB2BucketName(id));
            await host.SaveB2TransferAccountAsync(id, "test", "fixture", default, " home ");
            await Assert.ThrowsExceptionAsync<IOException>(() => host.SaveB2TransferAccountAsync(id, "test", "fixture", default, "unknown"));
        }
        await using var reopened = Open();
        Assert.AreEqual("home", reopened.SavedB2BucketName(id));
        var roots = await reopened.GetTransferRootsAsync("b2", id, default);
        Assert.AreEqual(2, roots.Count);
        Assert.AreEqual("home", reopened.PreferredDriveRoot("b2", id, roots)?.ContainerId);
        Assert.IsNull(reopened.PreferredDriveRoot("b2", id, [roots[0]]));
        Assert.IsNull(reopened.PreferredDriveRoot("b2", id, [roots[1] with { AccountId = "other" }]));
        Assert.IsFalse(reopened.Settings.IsConfigured);
    }

    private sealed class B2AccountTransport(IReadOnlyDictionary<string, B2TransferEndpointTests.Server> accounts) : HttpMessageHandler
    {
        private B2TransferEndpointTests.Server? _server;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/b2_authorize_account", StringComparison.Ordinal))
            {
                var key = Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)).Split(':')[0];
                _server = accounts[key];
            }
            return (_server ?? throw new AssertFailedException("B2 request before authorization.")).SendAsync(request, token);
        }
    }

    [TestMethod]
    public async Task PurgeUsesConfiguredAccountsAndOnlyDeletesExplicitlyPreviewedCurrentVersions()
    {
        var manager = Manager();
        var b2 = Pack<B2Connector>("b2");
        var storagePack = Pack<StorageComponent>("fixture.shared");
        var unsupported = Pack<DependentProvider>("fixture.dependent", deps: [Dep("fixture.shared")]);
        await manager.InstallAsync(manager.Plan(["b2", "fixture.dependent"], imports: [b2, storagePack, unsupported]));
        using var server = new B2TransferEndpointTests.Server();
        var storage = new ClientStorage(Path.Combine(_root, "state"));
        var local = Path.Combine(_root, "local");
        Directory.CreateDirectory(local); File.WriteAllText(Path.Combine(local, "keep.tmp"), "local data");
        storage.SaveSettings(new() { KeyId = "backup-key", AccountId = "account", BucketId = "bucket", BucketName = "bucket",
            RootPath = local, Prefix = "backup/", GuidedExclusions = [new("*.tmp", ExclusionTarget.Files)] });
        await using var controller = new ClientController(storage, _ => Assert.Fail(), false, _ => null, manager, () => new B2TransferEndpointTests.Handler(server));
        Assert.AreEqual(0, controller.PurgeAccounts().Count);
        await controller.ConnectCustomAccountAsync("fixture.dependent", new Dictionary<string,string> { ["key"] = "test" }, default);
        var noPurge = controller.PurgeAccounts().Single();
        StringAssert.Contains(noPurge.Issue!, "does not support");
        await Assert.ThrowsExceptionAsync<NotSupportedException>(() => controller.PreviewPurgeAsync(
            new(noPurge.Provider, noPurge.AccountId, "bucket", "", "", "Test"), [], default));
        await controller.ConnectCustomAccountAsync("b2", new Dictionary<string,string> { ["keyId"] = "other-key", ["applicationKey"] = "fixture" }, default);
        var account = controller.PurgeAccounts().Single(a => a.Provider == "b2"); Assert.IsNull(account.Issue);
        var scope = (await controller.GetTransferRootsAsync("b2", account.AccountId, default)).Single();
        CloudPurgeRule[] rules = [new(PurgeRuleKind.Glob, "*.tmp", ExclusionTarget.Files), CloudPurgeRule.FromGuided(RuleSuggestions.All[0].Rule)];
        controller.SavePurgeRules(scope, rules); CollectionAssert.AreEqual(rules, controller.LoadPurgeRules(scope));
        Assert.AreEqual(0, controller.LoadPurgeRules(scope with { Path = "another/" }).Length);
        foreach (var (id, key) in new[] { ("remove", "build/node_modules/package"), ("excluded", "backup/keep.tmp"),
            ("sync-owned", "backup/node_modules/keep"), ("changed", "y.tmp"), ("special", ".cloudinlet/a.tmp"), ("unrelated", "z") })
            server.Seed(id, "bucket", key, 3, B2TransferEndpointTests.Server.Digest(3));
        using var preview = await controller.PreviewPurgeAsync(scope, rules, default);
        Assert.AreEqual(3L, preview.Count); Assert.AreEqual(1L, preview.Protected); Assert.AreEqual(0, server.DeleteCalls);
        Assert.AreEqual(2, preview.Page(0, 2).Count); Assert.AreEqual(1, preview.Page(2, 2).Count);
        server.Files.TryRemove("changed", out _);
        server.Seed("replacement", "bucket", "y.tmp", 3, B2TransferEndpointTests.Server.Digest(3));
        server.Seed("new", "bucket", "new.tmp", 3, B2TransferEndpointTests.Server.Digest(3));
        var result = await controller.PurgeReviewedAsync(preview, null, default);
        Assert.AreEqual(2L, result.Removed); Assert.AreEqual(1L, result.Unconfirmed); Assert.AreEqual(2, server.DeleteCalls);
        CollectionAssert.AreEquivalent(new[] { "sync-owned", "replacement", "special", "unrelated", "new" }, server.Files.Keys.ToArray());
        Assert.AreEqual("local data", File.ReadAllText(Path.Combine(local, "keep.tmp")));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => controller.PurgeReviewedAsync(preview, null, default));
    }

    private sealed class GraphFixture : HttpMessageHandler
    {
        private readonly byte[] _data = Enumerable.Range(0, 8192).Select(i => (byte)(i % 251)).ToArray();
        public string Hash => Convert.ToHexString(SHA1.HashData(_data)).ToLowerInvariant();
        public int Ranges;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var uri = req.RequestUri!;
            if (uri.Host == "payload.invalid")
            {
                Assert.IsNull(req.Headers.Authorization);
                var range = req.Headers.Range!.Ranges.Single(); var offset = (int)range.From!.Value; var end = (int)range.To!.Value;
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(_data[offset..(end + 1)]) };
                response.Content.Headers.ContentRange = new(offset, end, _data.Length); Ranges++;
                return Task.FromResult(response);
            }
            Assert.AreEqual("graph.microsoft.com", uri.Host);
            var item = new Dictionary<string, object> { ["id"] = "item", ["name"] = "transfer.bin", ["size"] = _data.Length,
                ["eTag"] = "version-1", ["file"] = new { hashes = new { sha1Hash = Hash } }, ["lastModifiedDateTime"] = "2026-10-05T00:00:00Z",
                ["@microsoft.graph.downloadUrl"] = "https://payload.invalid/file" };
            object result = uri.AbsolutePath.EndsWith("/children") ? new { value = new[] { item } } : item;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result), Encoding.UTF8, "application/json") });
        }
    }
    private sealed class TestProtector : ITransferCheckpointProtector
    { public byte[] Protect(byte[] bytes) => bytes; public byte[] Unprotect(byte[] bytes) => bytes; }
}
