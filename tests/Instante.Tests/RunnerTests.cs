using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instante.Core;
using Xunit;

namespace Instante.Tests
{
    /// <summary>Usa a configuração global do processo, por isso todos os testes do executor ficam nesta classe (rodam em sequência).</summary>
    public sealed class RunnerTests : IDisposable
    {
        private readonly string temp = Path.Combine(Path.GetTempPath(), "instante-test-" + Guid.NewGuid().ToString("N"));
        private readonly string source, local, network;
        private readonly Config config = new Config();

        public RunnerTests()
        {
            source = Path.Combine(temp, "origem"); local = Path.Combine(temp, "local"); network = Path.Combine(temp, "rede");
            Directory.CreateDirectory(source);
            AppPaths.DataDir = Path.Combine(temp, "dados");
            config.Sources.Add(source);
            config.Local = local;
            config.Network = network;
        }

        public void Dispose() => Directory.Delete(temp, true);

        private void Write(string name, string text) => File.WriteAllText(Path.Combine(source, name), text);
        private static void Run(Job job) => Assert.Equal(BackupRunner.Ok, BackupRunner.Run(job));
        private static Repository Open(string destination) => Repository.Open(Config.ResolveRepository(destination));
        private static KeyValues State => AppPaths.Read(AppPaths.State);

        /// <summary>Tudo que há em um destino: pontos de referência e registros do diário.</summary>
        private static string[] All(string destination)
        {
            using (var r = Open(destination))
            {
                var h = new History(r);
                return h.Snapshots.Select(s => s.Id).Concat(h.Commits.Select(c => c.TimeUtc.Ticks.ToString())).ToArray();
            }
        }

        private int Pending() { using (var r = Open(local)) return Synchronizer.Pending(config, State, new History(r)); }

        private string[] Versions(string destination, string file)
        {
            using (var r = Open(destination))
                return new History(r).Versions(new[] { source, file }).Select(v => Encoding.UTF8.GetString(r.ContentBlobs(v.Entry).SelectMany(h => r.Read(h)).ToArray())).ToArray();
        }

        private void AssertSame()
        {
            Assert.Equal(All(local), All(network));
            foreach (var d in new[] { local, network }) using (var r = Open(d)) Assert.Empty(r.Verify(null, CancellationToken.None));
            Assert.Equal("", State.Get("syncerror"));
        }
        [Fact]
        public void UnavailableDestinationIsNotAnError()
        {
            Write("a.txt", "um");
            config.Local = "";
            config.Save();
            Assert.Equal(BackupRunner.Busy, BackupRunner.Run(Job.Scan));
            Assert.Equal(1, State.GetLong("offline"));
            Run(Job.Verify); Run(Job.Sync);
            Assert.True(string.IsNullOrEmpty(State.Get("error")));
            Assert.Null(State.Get("lastsuccess"));
            Assert.Null(State.Get("verify"));
            Assert.False(Directory.Exists(network)); // nunca cria o destino por conta própria

            Directory.CreateDirectory(network);
            Run(Job.Scan);
            Assert.NotNull(State.Get("lastsuccess"));
            Assert.Equal(0, State.GetLong("offline"));
        }

        [Fact]
        public void LocalKeepsVersionsWhileNetworkIsAwayThenSynchronizes()
        {
            Directory.CreateDirectory(local);
            config.Save();
            for (int i = 1; i <= 3; i++) { Write("a.txt", "versão " + i); Run(Job.Scan); Run(Job.Sync); }
            Assert.False(Directory.Exists(network));
            Assert.Equal("", State.Get("syncerror"));
            Assert.Equal(network, State.Get("away"));
            Assert.Equal(3, Pending());

            Directory.CreateDirectory(network);
            Run(Job.Sync);
            AssertSame();
            Assert.Equal(new[] { "versão 3", "versão 2", "versão 1" }, Versions(network, "a.txt"));
            Assert.Equal(0, Pending());
            Assert.Equal("", State.Get("away"));
        }

        [Fact]
        public void ExistingNetworkHistoryComesToNewLocalFolder()
        {
            Directory.CreateDirectory(network);
            config.Local = "";
            config.Save();
            Write("a.txt", "antiga"); Run(Job.Scan);

            Directory.CreateDirectory(local);
            config.Local = local;
            config.Save();
            Write("a.txt", "nova"); Run(Job.Scan); Run(Job.Sync);
            AssertSame();
            Assert.Equal(new[] { "nova", "antiga" }, Versions(local, "a.txt"));
        }

        [Fact]
        public void HistoriesWrittenApartAreMerged()
        {
            Directory.CreateDirectory(local); Directory.CreateDirectory(network);
            config.Save();
            Write("a.txt", "um"); Run(Job.Scan); Run(Job.Sync);
            Directory.Move(local, local + "-fora");
            Write("a.txt", "dois"); Run(Job.Scan); // direto na rede
            Directory.Move(local + "-fora", local);
            Write("a.txt", "três"); Write("b.txt", "b"); Run(Job.Scan); Run(Job.Sync);
            AssertSame();
            foreach (var d in new[] { local, network }) Assert.Equal(new[] { "três", "dois", "um" }, Versions(d, "a.txt"));
            Run(Job.Scan); // refaz os totais com um ponto de referência novo
            using (var r = Open(local))
            {
                var root = new History(r).Now().Roots().Single();
                Assert.Equal(2, root.FileCount);
                Assert.Equal(6, root.Size);
            }
        }

        [Fact]
        public void DeletedManualCopyDoesNotComeBack()
        {
            Directory.CreateDirectory(local); Directory.CreateDirectory(network);
            config.Save();
            Write("a.txt", "v0"); Run(Job.Scan);
            string root = Config.ResolveRepository(local);
            Snapshot manual;
            using (var r = Open(local)) // como as versões anteriores do programa gravavam
            {
                r.Lock();
                var s = r.ListSnapshots().Single();
                r.SaveSnapshot(new Snapshot { TimeUtc = s.TimeUtc.AddSeconds(1), Root = s.Root, Files = s.Files, Bytes = s.Bytes, Manual = true });
                manual = r.ListSnapshots().First();
                Assert.True(manual.Manual);
            }
            Run(Job.Sync);
            AssertSame();

            Directory.Move(network, network + "-fora");
            BackupRunner.DeleteSnapshot(root, manual);
            Run(Job.Sync); // ainda fora do ar: não pode esquecer a exclusão
            Directory.Move(network + "-fora", network);
            Run(Job.Sync);
            AssertSame();
            Assert.DoesNotContain(manual.Id, All(network));
            Assert.Empty(State.GetAll("deleted"));
        }

        [Fact]
        public void PeriodIsAppliedAndOldHistoryDoesNotComeBack()
        {
            Directory.CreateDirectory(local); Directory.CreateDirectory(network);
            config.Save();
            Write("a.txt", "atual"); Run(Job.Scan); Run(Job.Sync);
            // Pontos antigos nos dois lados: de 10 e de 8 meses atrás, um deles manual.
            foreach (var d in new[] { local, network })
                using (var r = Open(d))
                {
                    r.Lock();
                    var s = r.ListSnapshots().First();
                    foreach (int months in new[] { 10, 9, 8 })
                        r.SaveSnapshot(new Snapshot { TimeUtc = s.TimeUtc.AddMonths(-months), Root = s.Root, Files = 1, Bytes = 5, NewFiles = 1, Manual = months == 10 });
                }
            Run(Job.Scan);
            Assert.Equal(3, All(local).Length); // o manual, o de 8 meses (base do período) e o atual
            Run(Job.Sync);
            AssertSame();
        }

        [Fact]
        public void SpaceLimitAppliesToEachDestination()
        {
            Directory.CreateDirectory(local); Directory.CreateDirectory(network);
            config.LocalLimit = 10;
            config.Save();
            BackupRunner.LimitUnit = 1_000_000;
            try
            {
                for (int i = 0; i < 8; i++)
                {
                    var data = new byte[2_000_000];
                    new Random(i).NextBytes(data);
                    File.WriteAllBytes(Path.Combine(source, "a.bin"), data);
                    Run(Job.Scan); Run(Job.Sync);
                }
                Run(Job.Scan);
                Func<string, KeyValuePair<long, int>> look = d => { using (var r = Open(d)) return new KeyValuePair<long, int>(r.PackBytes(out _), new History(r).Versions(new[] { source, "a.bin" }).Count); };
                Assert.InRange(look(local).Key, 2_000_000, 10_000_000);
                Assert.InRange(look(local).Value, 1, 4);
                Assert.Equal(8, look(network).Value); // sem limite: fica com tudo
                Assert.Null(State.SpaceWarning());
                Run(Job.Sync);
                Assert.InRange(look(local).Value, 1, 4); // o que saiu por espaço não volta da rede

                config.LocalLimit = 1; // nem o estado atual cabe: avisa, mas não apaga
                config.Save();
                Run(Job.Scan); Run(Job.Scan);
                Assert.Contains(L.T("aumente o limite", "increase the limit"), State.SpaceWarning());
                Assert.True(look(local).Value >= 1);
                foreach (var d in new[] { local, network }) using (var r = Open(d)) Assert.Empty(r.Verify(null, CancellationToken.None));
            }
            finally { BackupRunner.LimitUnit = 1L << 30; }
        }

        [Fact]
        public void LostNetworkBackupIsNotRecreatedSilently()
        {
            Directory.CreateDirectory(local); Directory.CreateDirectory(network);
            config.Save();
            Write("a.txt", "um"); Run(Job.Scan); Run(Job.Sync);
            Directory.Delete(network, true); Directory.CreateDirectory(network); // outro disco no lugar
            Assert.Equal(BackupRunner.Failed, BackupRunner.Run(Job.Sync));
            Assert.NotEqual("", State.Get("syncerror"));
            Run(Job.Scan); // o local não é afetado
            Assert.Equal("", State.Get("error"));
        }

        [Fact]
        public async Task ChangesAreSavedDuringSync()
        {
            Directory.CreateDirectory(local); Directory.CreateDirectory(network);
            config.Save();
            for (int i = 0; i < 300; i++)
            {
                var data = new byte[400_000];
                new Random(i).NextBytes(data);
                File.WriteAllBytes(Path.Combine(source, "f" + i), data);
            }
            Run(Job.Scan);
            var sync = Task.Run(() => BackupRunner.Run(Job.Sync));
            Assert.True(SpinWait.SpinUntil(() => Directory.Exists(Path.Combine(network, "Historicopia")), 10000));
            Assert.Equal(BackupRunner.Busy, BackupRunner.Run(Job.Sync)); // só uma de cada vez
            Write("a.txt", "durante"); Run(Job.Scan);
            Assert.False(sync.IsCompleted);
            BackupRunner.RequestCancel(Job.Sync);
            Assert.Equal(BackupRunner.Canceled, await sync);
            Run(Job.Sync);
            AssertSame();
            Assert.Equal(new[] { "durante" }, Versions(network, "a.txt"));
        }

        [Fact]
        public async Task WatcherRecordsEachSaveByItself()
        {
            Directory.CreateDirectory(local);
            config.Network = "";
            config.Save();
            Write("a.txt", "v0"); Write("some.txt", "x");
            var watch = Task.Run(() => Watcher.Run());
            Func<Func<bool>, bool> soon = f => SpinWait.SpinUntil(() => { Thread.Sleep(50); return f(); }, 20000);
            try
            {
                Assert.True(soon(() => State.Get("lastsuccess") != null));
                Assert.Equal(BackupRunner.Busy, Watcher.Run());
                for (int i = 1; i <= 2; i++)
                {
                    Write("a.txt", "v" + i);
                    Assert.True(soon(() => Versions(local, "a.txt").Length == i + 1), "versão " + i);
                }
                // Como os editores salvam: grava ao lado e troca.
                Write("a.novo", "v3");
                File.Replace(Path.Combine(source, "a.novo"), Path.Combine(source, "a.txt"), null);
                Assert.True(soon(() => Versions(local, "a.txt").Length == 4), "troca");
                File.Delete(Path.Combine(source, "some.txt"));
                Directory.CreateDirectory(Path.Combine(source, "nova")); Write(@"nova\n.txt", "n");
                using (File.Open(Path.Combine(source, "preso.txt"), FileMode.Create, FileAccess.Write, FileShare.None)) Thread.Sleep(3000);
                Assert.True(soon(() =>
                {
                    using (var r = Open(local))
                    {
                        var now = new History(r).Now();
                        return now.Find(new[] { source, "some.txt" }) == null && now.Find(new[] { source, "nova", "n.txt" }) != null && now.Find(new[] { source, "preso.txt" }) != null;
                    }
                }), "exclusão, pasta e arquivo preso");

                string second = Path.Combine(temp, "origem2");
                Directory.CreateDirectory(second); File.WriteAllText(Path.Combine(second, "s.txt"), "s");
                config.Sources.Add(second); config.Save(); Watcher.Wake();
                Assert.True(soon(() => { using (var r = Open(local)) return new History(r).Now().Find(new[] { second, "s.txt" }) != null; }), "pasta nova na configuração");
            }
            finally { Assert.True(Watcher.Stop()); }
            Assert.Equal(BackupRunner.Ok, await watch);
            Assert.Equal(new[] { "v3", "v2", "v1", "v0" }, Versions(local, "a.txt"));
        }

        [Fact]
        public void BackupMadeUnderTheFormerNameIsStillUsed()
        {
            Directory.CreateDirectory(local); Directory.CreateDirectory(network);
            string machine = Environment.MachineName + "-" + Environment.UserName, old = Path.Combine(network, "Instante", machine);
            Repository.Create(old);
            var state = new KeyValues(); state.Add("repository", old);
            AppPaths.Write(AppPaths.State, state);
            config.Save();
            Write("a.txt", "um"); Run(Job.Scan); Run(Job.Sync);
            AssertSame();
            Assert.Equal(old, Config.ResolveRepository(network));
            Assert.Equal(Path.Combine(local, "Historicopia", machine), Config.ResolveRepository(local));
            Assert.False(Directory.Exists(Path.Combine(network, "Historicopia")));

            Directory.Delete(old, true); // sumiu: não pode recomeçar em silêncio com o nome novo
            Assert.Equal(BackupRunner.Failed, BackupRunner.Run(Job.Sync));
            Assert.False(Directory.Exists(Path.Combine(network, "Historicopia")));
        }

        /// <summary>Troca de computador: outra pasta de dados, sem nenhuma configuração.</summary>
        private void UseComputer(string name) => AppPaths.DataDir = Path.Combine(temp, name);

        private static void Recover(string from, Dictionary<string, string> targets)
        {
            using (var r = Recovery.Open(Recovery.Find(from).Single()))
            {
                Assert.Null(r.Problem(targets));
                r.Begin(targets);
                var restorer = new Restorer(r.Repo, DateTime.Now, CancellationToken.None);
                foreach (var i in r.Items(targets)) restorer.Restore(i.Key, i.Value);
                Assert.Empty(restorer.Errors);
                r.Finish(targets);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // as duas pastas trocam de lugar entre si: nenhum registro pode ser traduzido duas vezes
        public void NewComputerContinuesTheSameHistory(bool swap)
        {
            string second = Path.Combine(temp, "origem2");
            Directory.CreateDirectory(second); File.WriteAllText(Path.Combine(second, "s.txt"), "s1");
            Directory.CreateDirectory(local); Directory.CreateDirectory(network);
            config.Sources.Add(second);
            config.Retention.Months = 0;
            config.Exclusions.Add("*.xyz");
            config.NetworkLimit = 77;
            config.Save();
            Write("a.txt", "v1"); Directory.CreateDirectory(Path.Combine(source, "sub")); Write(@"sub\b.txt", "b"); Write("gone.txt", "g"); Run(Job.Scan);
            Write("a.txt", "v2"); File.Delete(Path.Combine(source, "gone.txt")); File.WriteAllText(Path.Combine(second, "s.txt"), "s2"); Run(Job.Scan); Run(Job.Sync);

            // O computador antigo se foi; no novo, as pastas ficam em outro lugar.
            UseComputer("dados-novo");
            Directory.Move(source, source + "-velha"); Directory.Move(second, second + "-velha"); Directory.Move(local, local + "-velha");
            string first = swap ? second : Path.Combine(temp, "novo", "um"), other = swap ? source : Path.Combine(temp, "novo", "dois");
            Recover(network, new Dictionary<string, string> { { source, first }, { second, other } });
            Assert.Equal("v2", File.ReadAllText(Path.Combine(first, "a.txt")));
            Assert.Equal("b", File.ReadAllText(Path.Combine(first, @"sub\b.txt")));
            Assert.Equal("s2", File.ReadAllText(Path.Combine(other, "s.txt")));
            Assert.False(File.Exists(Path.Combine(first, "gone.txt")));

            var c = Config.Load();
            string repository = c.Destinations.Single();
            Assert.Equal(new[] { first, other }, c.Sources);
            Assert.Equal(0, c.Retention.Months);
            Assert.Equal(77, c.LimitFor(repository));
            Assert.Contains("*.xyz", c.Exclusions);

            int before = All(repository).Length;
            Run(Job.Scan);
            Assert.Equal(before, All(repository).Length); // nada mudou: nada é registrado nem gravado de novo
            File.WriteAllText(Path.Combine(first, "a.txt"), "v3"); Run(Job.Scan);

            // Um destino local novo recebe tudo, com os mesmos nomes; uma sincronização repetida não muda nada.
            Directory.CreateDirectory(local);
            c.Local = local; c.Network = repository; c.LocalLimit = c.NetworkLimit = 0; c.Save();
            Run(Job.Scan); Run(Job.Sync); Run(Job.Sync);
            foreach (var d in new[] { local, repository })
                using (var r = Open(d))
                {
                    var h = new History(r);
                    Func<string, string, string[]> versions = (root, name) => h.Versions(new[] { root, name }).Select(v => Encoding.UTF8.GetString(r.ContentBlobs(v.Entry).SelectMany(x => r.Read(x)).ToArray())).ToArray();
                    Assert.Equal(new[] { "v3", "v2", "v1" }, versions(first, "a.txt"));
                    Assert.Equal(new[] { "s2", "s1" }, versions(other, "s.txt"));
                    Assert.Equal(new[] { "g" }, versions(first, "gone.txt"));
                    Assert.Equal(new[] { first, other }.OrderBy(x => x), h.Now().Roots().Select(x => x.Name).OrderBy(x => x));
                    Assert.Contains(h.DeletedIn(new[] { first }, DateTime.MaxValue, h.Repo.Children(h.Now().Find(new[] { first }))), e => e.Name == "gone.txt");
                    Assert.DoesNotContain(h.Commits.SelectMany(x => x.Visible), x => x.Path.Length == 1 && x.Kind == ChangeKind.Delete);
                    Assert.Empty(r.Verify(null, CancellationToken.None));
                }
        }

        [Fact]
        public void OldComputerCannotWriteAfterRecovery()
        {
            Directory.CreateDirectory(local); Directory.CreateDirectory(network);
            config.Save();
            Write("a.txt", "v1"); Run(Job.Scan); Run(Job.Sync);

            UseComputer("dados-novo");
            string target = Path.Combine(temp, "novo");
            Recover(network, new Dictionary<string, string> { { source, target } });
            int before = All(network).Length;

            UseComputer("dados");
            Write("a.txt", "do antigo"); Run(Job.Scan); // a pasta local continua sendo dele
            Assert.Equal(BackupRunner.Failed, BackupRunner.Run(Job.Sync));
            Assert.Contains(L.T("recuperado no computador", "recovered on computer"), State.Get("syncerror"));
            Assert.Equal(before, All(network).Length);
            config.Local = ""; config.Save();
            Assert.Equal(BackupRunner.Failed, BackupRunner.Run(Job.Scan));
            Assert.Equal(before, All(network).Length);

            UseComputer("dados-novo");
            File.WriteAllText(Path.Combine(target, "a.txt"), "do novo"); Run(Job.Scan);
            UseComputer("dados"); // e pode ser retomado, pelo mesmo caminho
            Directory.Delete(source, true);
            Recover(network, new Dictionary<string, string> { { target, source } });
            Assert.Equal("do novo", File.ReadAllText(Path.Combine(source, "a.txt")));
            Assert.Equal(new[] { "do novo", "v1" }, Versions(Config.Load().Destinations.Single(), "a.txt"));
        }

        [Fact]
        public void OpenRepositoryNoticesTheChangeOfComputer()
        {
            Directory.CreateDirectory(network);
            config.Local = ""; config.Save();
            Write("a.txt", "v1"); Run(Job.Scan);
            using (var keeper = new Keeper())
            {
                Assert.Equal(BackupRunner.Ok, keeper.Scan(CancellationToken.None));
                UseComputer("dados-novo");
                Recover(network, new Dictionary<string, string> { { source, Path.Combine(temp, "novo") } });
                UseComputer("dados");
                Write("a.txt", "v2");
                Assert.Equal(BackupRunner.Busy, keeper.Scan(CancellationToken.None));
                Assert.Equal(BackupRunner.Failed, keeper.Scan(CancellationToken.None));
            }
            Assert.Contains(L.T("recuperado no computador", "recovered on computer"), State.Get("error"));
        }

        [Fact]
        public void RecoveryWithoutKnownPeriodNeverTrimsOldHistory()
        {
            Directory.CreateDirectory(network);
            config.Local = ""; config.Save();
            Write("a.txt", "v1"); Run(Job.Scan);
            string root = Config.ResolveRepository(network);
            using (var r = Open(network))
            {
                r.Lock();
                var s = r.ListSnapshots().Single();
                r.SaveSnapshot(new Snapshot { TimeUtc = s.TimeUtc.AddMonths(-9), Root = s.Root, Files = 1, NewFiles = 1 });
                r.SaveSnapshot(new Snapshot { TimeUtc = s.TimeUtc.AddMonths(-8), Root = s.Root, Files = 1, NewFiles = 1 });
            }
            File.Delete(Path.Combine(root, "settings.txt")); // gravado por uma versão anterior do programa
            UseComputer("dados-novo");
            Recover(network, new Dictionary<string, string> { { source, Path.Combine(temp, "novo") } });
            Assert.Equal(0, Config.Load().Retention.Months);
            Run(Job.Scan);
            Assert.Equal(3, All(root).Length);
        }

        [Fact]
        public void SuggestedFoldersFollowTheNewUser()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), system = Path.GetPathRoot(Environment.SystemDirectory);
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            Assert.Equal(documents, Recovery.Suggest(@"C:\Users\pessoa-antiga\Documents"));
            Assert.Equal(Path.Combine(documents, "Casa"), Recovery.Suggest(@"C:\Users\pessoa-antiga\OneDrive\Documentos\Casa"));
            Assert.Equal(Path.Combine(profile, "Projetos", "x"), Recovery.Suggest(@"C:\Users\pessoa-antiga\Projetos\x"));
            Assert.Equal(source, Recovery.Suggest(source));
            Assert.Equal(@"\\nas\fotos", Recovery.Suggest(@"\\nas\fotos"));
            char missing = "QRSTUVWXYZ".First(c => !Directory.Exists(c + @":\"));
            Assert.Equal(system + "Fotos", Recovery.Suggest(missing + @":\Fotos"));
            Assert.Equal(new[] { documents, documents + " (2)" }, Recovery.Suggest(new[] { @"C:\Users\a-antiga\Documents", @"C:\Users\b-antiga\Documents" }));
        }

        [Fact]
        public void ConflictingRecoveryFoldersAreRefused()
        {
            string second = Path.Combine(temp, "origem2");
            Directory.CreateDirectory(second); Directory.CreateDirectory(network);
            config.Sources.Add(second); config.Local = ""; config.Save();
            Write("a.txt", "v1"); Run(Job.Scan);
            using (var r = Recovery.Open(Recovery.Find(network).Single()))
            {
                string x = Path.Combine(temp, "x");
                Assert.NotNull(r.Problem(new Dictionary<string, string>()));
                Assert.NotNull(r.Problem(new Dictionary<string, string> { { source, x }, { second, x + @"\y" } }));
                Assert.NotNull(r.Problem(new Dictionary<string, string> { { source, second } }));
                Assert.NotNull(r.Problem(new Dictionary<string, string> { { source, r.Repo.Root + @"\y" } }));
                Assert.Null(r.Problem(new Dictionary<string, string> { { source, x }, { second, second } }));
            }
        }

        [Fact]
        public async Task StoreVersionTakesOverFromTheStandaloneOne()
        {
            Directory.CreateDirectory(local);
            config.Network = ""; config.Save();
            Write("a.txt", "v1");
            string former = AppPaths.DataDir;
            var watch = Task.Run(() => Watcher.Run());
            Assert.True(SpinWait.SpinUntil(() => State.Get("lastsuccess") != null, 20000));

            UseComputer("dados-loja");
            bool removed = false;
            AppPaths.UpdateState(s => s.Set("notice", 1));
            StorePackage.Import(former, () => removed = true);
            Assert.Equal(BackupRunner.Ok, await watch); // a versão avulsa parou
            Assert.True(removed);
            Assert.Equal(1, State.GetLong("notice"));
            Assert.NotEmpty(State.GetAll("repository"));
            Assert.Equal(Path.Combine(temp, "dados-loja"), AppPaths.DataDir);
            Assert.True(Config.Load().Automatic);
            Assert.Equal(config.Sources, Config.Load().Sources);
            Write("a.txt", "v2"); Run(Job.Scan);
            Assert.Equal(new[] { "v2", "v1" }, Versions(local, "a.txt"));

            UseComputer("dados");
            Assert.False(Config.Load().Automatic); // e não volta a gravar no mesmo backup
            Assert.Equal(config.Sources, Config.Load().Sources);
        }

        [Fact]
        public void OnlyAppDataIsRedirected()
        {
            Assert.False(StorePackage.IsPackaged);
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.True(StorePackage.IsRedirected(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) + @"\x"));
            Assert.True(StorePackage.IsRedirected(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
            Assert.False(StorePackage.IsRedirected(profile + @"\Documents\x"));
            Assert.False(StorePackage.IsRedirected(profile));
            Assert.False(StorePackage.IsRedirected(@"\\nas\x"));
            StorePackage.CheckWritable(temp); // fora de um pacote, nada muda
        }

        [Fact]
        public void FormerScheduledTaskIsReplaced()
        {
            string former = "InstanteTeste-" + Guid.NewGuid().ToString("N");
            Assert.StartsWith("Instante-", Scheduler.TaskName); // pasta de dados de teste: nunca a tarefa real
            Scheduler.Adopt(former);
            Assert.False(Scheduler.IsEnabled); // sem tarefa antiga, não agenda nada por conta própria
            Schtasks("/Create /F /SC ONCE /ST 23:59 /TR cmd.exe /TN " + former);
            try
            {
                Scheduler.Adopt(former);
                Assert.True(Scheduler.IsEnabled);
                Assert.NotEqual(0, Schtasks("/Query /TN " + former));
            }
            finally { Scheduler.Disable(); Schtasks("/Delete /F /TN " + former); }
            Assert.False(Scheduler.IsEnabled);
        }

        private static int Schtasks(string arguments)
        {
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", arguments) { UseShellExecute = false, CreateNoWindow = true }))
            {
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        [Fact]
        public void OldSingleDestinationIsMigrated()
        {
            var kv = new KeyValues();
            kv.Set("destination", @"\\nas\backup"); kv.Add("source", source);
            AppPaths.Write(AppPaths.Config, kv);
            var c = Config.Load();
            Assert.Equal(new[] { "", @"\\nas\backup" }, new[] { c.Local, c.Network });
            c.Local = local; c.Save();
            Assert.Equal(new[] { local, @"\\nas\backup" }, Config.Load().Destinations);

            kv.Set("destination", local);
            AppPaths.Write(AppPaths.Config, kv);
            c = Config.Load();
            Assert.Equal(new[] { local, "" }, new[] { c.Local, c.Network });
        }
    }
}
