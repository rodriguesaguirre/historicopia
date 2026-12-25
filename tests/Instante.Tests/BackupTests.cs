using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Instante.Core;
using Xunit;

namespace Instante.Tests
{
    /// <summary>Pastas temporárias próprias por teste; cada classe roda em paralelo com as outras.</summary>
    public abstract class BackupFixture : IDisposable
    {
        private protected readonly string temp = Path.Combine(Path.GetTempPath(), "instante-test-" + Guid.NewGuid().ToString("N"));
        private protected readonly string source, repoPath, output;
        private protected readonly Config config = new Config();

        protected BackupFixture()
        {
            source = Path.Combine(temp, "origem");
            repoPath = Path.Combine(temp, "destino");
            output = Path.Combine(temp, "saida");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(output);
            Repository.Create(repoPath);
            config.Sources.Add(source);
        }

        public void Dispose()
        {
            foreach (var f in Directory.GetFiles(FileSystem.Long(temp), "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(FileSystem.Long(temp), true);
        }

        private protected string Write(string name, string text) => Write(name, Encoding.UTF8.GetBytes(text));
        private protected string Write(string name, byte[] data)
        {
            string p = Path.Combine(source, name);
            Directory.CreateDirectory(FileSystem.Long(Path.GetDirectoryName(p)));
            File.WriteAllBytes(FileSystem.Long(p), data);
            return p;
        }

        private protected static byte[] Random(int size, int seed)
        {
            var b = new byte[size];
            new Random(seed).NextBytes(b);
            return b;
        }

        private protected Snapshot Backup() => Backup(out _);
        private protected Snapshot Backup(out BackupEngine engine)
        {
            using (var repo = Repository.Open(repoPath))
            {
                repo.Lock();
                var history = new History(repo);
                engine = new BackupEngine(history, config, null, CancellationToken.None) { Renew = true };
                engine.Scan();
                return history.Snapshots.Last();
            }
        }

        private protected byte[] Content(Snapshot s, params string[] path)
        {
            using (var repo = Repository.Open(repoPath))
            {
                var e = repo.Find(s, new[] { source }.Concat(path));
                return e == null ? null : repo.ContentBlobs(e).SelectMany(h => repo.Read(h)).ToArray();
            }
        }

        private protected void AssertHealthy()
        {
            using (var repo = Repository.Open(repoPath)) Assert.Empty(repo.Verify(null, CancellationToken.None));
        }
    }

    public sealed class BackupTests : BackupFixture
    {
        [Fact]
        public void EachSnapshotKeepsItsOwnVersion()
        {
            Write("a.txt", "um"); Write(@"sub\b.txt", "bê"); Write("vazio.txt", "");
            var s1 = Backup();
            Write("a.txt", "dois!"); File.Delete(Path.Combine(source, @"sub\b.txt")); Write("c.txt", "novo");
            var s2 = Backup();

            Assert.Equal("um", Encoding.UTF8.GetString(Content(s1, "a.txt")));
            Assert.Equal("dois!", Encoding.UTF8.GetString(Content(s2, "a.txt")));
            Assert.Equal("bê", Encoding.UTF8.GetString(Content(s1, "sub", "b.txt")));
            Assert.Null(Content(s2, "sub", "b.txt"));
            Assert.Empty(Content(s2, "vazio.txt"));
            Assert.Equal(3, s1.NewFiles);
            Assert.False(s2.HasChanges); // as alterações estão no diário; o ponto de referência não aparece na linha do tempo
            using (var repo = Repository.Open(repoPath))
                Assert.Equal(new[] { "a.txt", "b.txt", "c.txt" }, new History(repo).Commits.Single().Visible.Select(c => c.Path.Last()).OrderBy(n => n));
            AssertHealthy();
        }

        [Fact]
        public void UnchangedAndDuplicatedFilesCostAlmostNothing()
        {
            Write("x.bin", Random(5_000_000, 2));
            Backup();
            Assert.InRange(Backup().StoredBytes, 0, 100);
            Write(@"copia\y.bin", Random(5_000_000, 2));
            Assert.InRange(Backup().StoredBytes, 0, 10_000);
        }

        [Fact]
        public void GarbageCollectionFreesSpaceAndKeepsTheRest()
        {
            Write("fica.bin", Random(3_000_000, 3));
            string big = Write("sai.bin", Random(20_000_000, 4));
            var s1 = Backup();
            File.Delete(big);
            var s2 = Backup();
            using (var repo = Repository.Open(repoPath))
            {
                repo.Lock();
                Assert.InRange(repo.CollectGarbage(CancellationToken.None), long.MinValue, 0); // tudo ainda em uso
                repo.DeleteSnapshot(s1);
                Assert.InRange(repo.CollectGarbage(CancellationToken.None), 19_000_000, 21_000_000);
            }
            AssertHealthy();
            Assert.True(Content(s2, "fica.bin").SequenceEqual(Random(3_000_000, 3)));
        }

        [Fact]
        public void OpenBrowserSurvivesCleanup()
        {
            Write("fica.txt", "fica"); string big = Write("sai.bin", Random(5_000_000, 5));
            var s1 = Backup();
            File.Delete(big);
            var s2 = Backup();
            using (var viewer = Repository.Open(repoPath))
            {
                viewer.ReadRoot(s2);
                using (var repo = Repository.Open(repoPath)) { repo.Lock(); repo.DeleteSnapshot(s1); repo.CollectGarbage(CancellationToken.None); }
                var e = viewer.Find(s2, new[] { source, "fica.txt" });
                Assert.Equal("fica", Encoding.UTF8.GetString(viewer.Read(e.Blobs[0])));
            }
        }

        [Fact]
        public void LockedFileKeepsPreviousVersionAndWarns()
        {
            string p = Write("a.txt", "antes"); Write("b.txt", "b");
            Backup();
            Write("a.txt", "depois!");
            using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var s = Backup(out var engine);
                Assert.Single(engine.Warnings);
                Assert.Equal("antes", Encoding.UTF8.GetString(Content(s, "a.txt")));
            }
            Assert.Equal("depois!", Encoding.UTF8.GetString(Content(Backup(), "a.txt")));
        }

        [Fact]
        public void MissingSourceKeepsPreviousContent()
        {
            Write("a.txt", "um");
            Backup();
            Directory.Move(source, source + "2");
            var s = Backup(out var engine);
            Assert.Single(engine.Warnings);
            Assert.Equal("um", Encoding.UTF8.GetString(Content(s, "a.txt")));
        }

        [Fact]
        public void ExclusionsAndOwnRepositoryAreSkipped()
        {
            config.Exclusions.Clear();
            config.Exclusions.AddRange(new[] { "*.tmp", "node_modules", source + @"\privado" });
            Write("a.tmp", "x"); Write(@"node_modules\m.js", "x"); Write(@"privado\p.txt", "x"); Write("ok.txt", "x");
            config.Sources[0] = temp; // o destino fica dentro da pasta monitorada
            var s = Backup();
            Assert.Equal(1, s.Files);
        }

        [Fact]
        public void JunctionLoopIsIgnored()
        {
            Write("a.txt", "x");
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{source}\\ciclo\" \"{source}\"")
                { UseShellExecute = false, CreateNoWindow = true });
            p.WaitForExit();
            Assert.True(Directory.Exists(Path.Combine(source, "ciclo")));
            try { Assert.Equal(1, Backup().Files); }
            finally { Directory.Delete(Path.Combine(source, "ciclo")); }
        }

        [Fact]
        public void LongPathsRoundTrip()
        {
            string deep = string.Join("\\", Enumerable.Repeat(new string('p', 60), 7)) + @"\ação 日本.txt";
            Write(deep, "longe");
            var s = Backup();
            using (var repo = Repository.Open(repoPath))
            {
                var r = new Restorer(repo, s.Time, CancellationToken.None);
                r.Restore(repo.ReadRoot(s)[0], Path.Combine(output, "r"));
                Assert.Empty(r.Errors);
            }
            Assert.Equal("longe", File.ReadAllText(FileSystem.Long(Path.Combine(output, "r", deep))));
        }

        [Fact]
        public void RestoreHandlesConflicts()
        {
            string p = Write("a.txt", "original");
            var date = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(p, date);
            File.SetAttributes(p, FileAttributes.ReadOnly);
            var s = Backup();
            using (var repo = Repository.Open(repoPath))
            {
                var e = repo.Find(s, new[] { source, "a.txt" });
                Func<ConflictChoice, Restorer> restore = c =>
                {
                    var r = new Restorer(repo, s.Time, CancellationToken.None) { OnConflict = (x, y) => c };
                    r.Restore(e, p);
                    Assert.Empty(r.Errors);
                    return r;
                };
                Assert.Equal(1, restore(ConflictChoice.Overwrite).AlreadyEqual);

                File.SetAttributes(p, FileAttributes.Normal);
                File.WriteAllText(p, "editado");
                Assert.Equal(1, restore(ConflictChoice.Skip).Skipped);
                Assert.Equal("editado", File.ReadAllText(p));

                Assert.Equal(1, restore(ConflictChoice.KeepBoth).Restored);
                Assert.Equal("editado", File.ReadAllText(p));
                Assert.Equal(2, Directory.GetFiles(source).Length);

                File.SetAttributes(p, FileAttributes.ReadOnly);
                Assert.Equal(1, restore(ConflictChoice.Overwrite).Restored);
                Assert.Equal("original", File.ReadAllText(p));
                Assert.Equal(date, File.GetLastWriteTimeUtc(p));
                Assert.True((File.GetAttributes(p) & FileAttributes.ReadOnly) != 0);
            }
        }

        [Fact]
        public void CorruptionIsDetectedAndNeverRestored()
        {
            Write("a.bin", Random(500_000, 6));
            var s = Backup();
            string pack = Directory.GetFiles(repoPath, "d-*.pack", SearchOption.AllDirectories).Single();
            var bytes = File.ReadAllBytes(pack);
            bytes[200_000] ^= 0xFF;
            File.WriteAllBytes(pack, bytes);
            using (var repo = Repository.Open(repoPath))
            {
                Assert.Single(repo.Verify(null, CancellationToken.None));
                var r = new Restorer(repo, s.Time, CancellationToken.None);
                r.Restore(repo.Find(s, new[] { source, "a.bin" }), Path.Combine(output, "a.bin"));
                Assert.Single(r.Errors);
                Assert.Empty(Directory.GetFiles(output));
            }
        }

        [Fact]
        public void DamagedIndexIsRebuiltFromPacks()
        {
            Write("a.txt", "um"); var s = Backup();
            foreach (var f in Directory.GetFiles(Path.Combine(repoPath, "index"))) File.WriteAllText(f, "lixo que não é um índice, com mais de quarenta bytes");
            Assert.Equal("um", Encoding.UTF8.GetString(Content(s, "a.txt")));
            AssertHealthy();
        }

        [Fact]
        public void LostPackIsHealedByNextBackup()
        {
            Write("a.bin", Random(500_000, 7));
            Backup();
            File.Delete(Directory.GetFiles(repoPath, "d-*.pack", SearchOption.AllDirectories).Single());
            Assert.True(Content(Backup(), "a.bin").SequenceEqual(Random(500_000, 7)));
        }

        [Fact]
        public void OnlyOneWriterAtATime()
        {
            using (var a = Repository.Open(repoPath))
            using (var b = Repository.Open(repoPath))
            {
                a.Lock();
                Assert.Throws<RepositoryBusyException>(() => b.Lock());
            }
        }

        [Fact]
        public void LocalCacheServesAndRecoversFromDamage()
        {
            string cache = Path.Combine(temp, "cache");
            Write(@"sub\a.txt", "um"); var s = Backup();
            for (int round = 0; round < 3; round++)
            {
                using (var repo = Repository.Open(repoPath, cache, true))
                    Assert.NotNull(repo.Find(s, new[] { source, "sub", "a.txt" }));
                var files = Directory.GetFiles(cache, "*", SearchOption.AllDirectories);
                Assert.Equal(2, files.Length); // um índice e um pacote de pastas
                if (round == 1) foreach (var f in files) { var b = File.ReadAllBytes(f); b[b.Length / 3] ^= 0xFF; File.WriteAllBytes(f, b); }
            }
        }

        [Fact]
        public void TreeWithPathTraversalIsRejected()
        {
            var bad = Tree.Serialize(new System.Collections.Generic.List<Entry> { new Entry { Name = @"..\fora.txt" } });
            Assert.Throws<InvalidDataException>(() => Tree.Deserialize(bad, false));
        }
    }

    public sealed class DeltaTests : BackupFixture
    {
        [Fact]
        public void SmallEditInBigFileStoresOnlyTheDelta()
        {
            var data = Random(40 * 1024 * 1024, 1);
            Write("grande.bin", data);
            var s1 = Backup();
            // Insere bytes no meio: tudo o que vem depois muda de posição.
            var edited = data.Take(20_000_000).Concat(new byte[] { 1, 2, 3 }).Concat(data.Skip(20_000_000)).ToArray();
            Write("grande.bin", edited);
            var s2 = Backup();

            Assert.InRange(s2.StoredBytes, 1, 3 * 1024 * 1024);
            Assert.True(Content(s1, "grande.bin").SequenceEqual(data));
            Assert.True(Content(s2, "grande.bin").SequenceEqual(edited));
        }
    }

    public sealed class HugeFileTests : BackupFixture
    {
        [Fact]
        public void HugeFileUsesIndirectLists()
        {
            var data = Random(60 * 1024 * 1024, 8);
            Write("g.bin", data);
            var s = Backup();
            using (var repo = Repository.Open(repoPath)) Assert.True(repo.Find(s, new[] { source, "g.bin" }).Indirect);
            Assert.True(Content(s, "g.bin").SequenceEqual(data));
            using (var repo = Repository.Open(repoPath)) { repo.Lock(); repo.CollectGarbage(CancellationToken.None); }
            AssertHealthy();
        }
    }

    public sealed class PackMergeTests : BackupFixture
    {
        [Fact]
        public void ManySmallPacksAreMerged()
        {
            for (int i = 0; i < 30; i++) { Write("f" + i + ".txt", "conteúdo " + i); Backup(); }
            using (var repo = Repository.Open(repoPath)) { repo.Lock(); repo.CollectGarbage(CancellationToken.None); }
            Assert.InRange(Directory.GetFiles(repoPath, "*.pack", SearchOption.AllDirectories).Length, 1, 2);
            Assert.Single(Directory.GetFiles(Path.Combine(repoPath, "index")));
            AssertHealthy();
        }
    }

    public sealed class ResumeTests : BackupFixture
    {
        [Fact]
        public void CanceledBackupResumesWithoutCopyingAgain()
        {
            for (int i = 0; i < 10; i++) Write("f" + i, Random(1_000_000, 100 + i));
            var cts = new CancellationTokenSource();
            using (var repo = Repository.Open(repoPath))
            {
                repo.Lock();
                Action<BackupProgress> stop = p => { if (p.Files == 9) cts.Cancel(); };
                Assert.Throws<OperationCanceledException>(() => new BackupEngine(new History(repo), config, stop, cts.Token).Scan());
                Assert.Empty(repo.ListSnapshots());
            }
            Assert.InRange(Backup().StoredBytes, 0, 3_000_000);
            AssertHealthy();
        }
    }
}
