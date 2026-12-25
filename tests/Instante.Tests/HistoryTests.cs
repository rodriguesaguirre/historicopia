using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Instante.Core;
using Xunit;

namespace Instante.Tests
{
    public sealed class HistoryTests : BackupFixture
    {
        private T With<T>(Func<History, T> f)
        {
            using (var repo = Repository.Open(repoPath)) { repo.Lock(); return f(new History(repo)); }
        }

        private BackupEngine Update(params string[] names) => With(h =>
        {
            var e = new BackupEngine(h, config, null, CancellationToken.None);
            e.Update(names.ToDictionary(n => Path.Combine(source, n), n => true));
            return e;
        });

        private BackupEngine Scan(bool renew = false) => With(h =>
        {
            var e = new BackupEngine(h, config, null, CancellationToken.None) { Renew = renew };
            e.Scan();
            return e;
        });

        private static string Text(Repository repo, Entry e) => Encoding.UTF8.GetString(repo.ContentBlobs(e).SelectMany(h => repo.Read(h)).ToArray());
        private string[] In(params string[] folder) => new[] { source }.Concat(folder).ToArray();

        [Fact]
        public void EverySaveIsAVersionAndDeletedFilesRemain()
        {
            Write(@"sub\a.txt", "v0"); Scan();
            for (int i = 1; i <= 3; i++) { Write(@"sub\a.txt", "v" + i); Update(@"sub\a.txt"); }
            File.Delete(Path.Combine(source, @"sub\a.txt")); Update(@"sub\a.txt");
            With(h =>
            {
                Assert.Equal(new[] { "v3", "v2", "v1", "v0" }, h.Versions(In("sub", "a.txt")).Select(v => Text(h.Repo, v.Entry)));
                Assert.Null(h.Now().Find(In("sub", "a.txt")));
                var gone = h.DeletedIn(In("sub"), DateTime.MaxValue, new Entry[0]).Single();
                Assert.Equal("v3", Text(h.Repo, gone));
                Assert.Equal(h.Commits.Last().TimeUtc, gone.DeletedUtc);
                Assert.Empty(h.DeletedIn(In("sub"), h.Commits[2].TimeUtc, new Entry[0]));
                Assert.Equal("v2", Text(h.Repo, h.At(h.Commits[1].TimeUtc).Find(In("sub", "a.txt"))));
                return 0;
            });
            Write(@"sub\a.txt", "voltou"); Update(@"sub\a.txt");
            With(h => { Assert.Empty(h.DeletedIn(In("sub"), DateTime.MaxValue, h.Repo.Children(h.Now().Find(In("sub"))))); return 0; });
            AssertHealthy();
        }

        [Fact]
        public void DeletedFolderCanBeRestoredWithItsContents()
        {
            Write("fica.txt", "x"); Scan();
            Write(@"p\q\um.txt", "um"); Write(@"p\dois.txt", "dois"); Update("p");
            Write(@"p\dois.txt", "dois, editado"); Update(@"p\dois.txt");
            Directory.Delete(Path.Combine(source, "p"), true); Update(@"p\dois.txt", @"p\q", "p");
            With(h =>
            {
                var c = h.Commits.Last();
                Assert.Equal("p", c.Changes.Single().Path.Last()); // uma exclusão, não uma por arquivo
                var old = h.At(c.TimeUtc.AddTicks(-1)).Find(In("p"));
                Assert.Equal(2, old.FileCount);
                var r = new Restorer(h.Repo, DateTime.Now, CancellationToken.None);
                r.Restore(old, Path.Combine(output, "p"));
                Assert.Empty(r.Errors);
                return 0;
            });
            Assert.Equal("um", File.ReadAllText(Path.Combine(output, @"p\q\um.txt")));
            Assert.Equal("dois, editado", File.ReadAllText(Path.Combine(output, @"p\dois.txt")));
        }

        [Fact]
        public void FolderErasedLittleByLittleComesBackWhole()
        {
            Write(@"p\q\1.txt", "1"); Write(@"p\q\2.txt", "2"); Write(@"p\3.txt", "3"); Scan();
            File.Delete(Path.Combine(source, @"p\q\1.txt")); Update(@"p\q\1.txt");
            Directory.Delete(Path.Combine(source, @"p\q"), true);
            Assert.Equal("q", Update(@"p\q\2.txt").Changes.Single().Path.Last()); // a pasta, não só o arquivo
            Directory.Delete(Path.Combine(source, "p"), true); Update(@"p\3.txt", "p");
            With(h =>
            {
                var gone = h.DeletedIn(In(), DateTime.MaxValue, new Entry[0]).Single();
                Assert.Equal(3, h.BeforeDeletion(In("p"), gone.DeletedUtc.Value).Find(In("p")).FileCount);
                return 0;
            });
        }

        [Fact]
        public void OnlyRealChangesBecomeVersions()
        {
            string p = Write("a.txt", "igual"); Scan();
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddMinutes(-5));
            Assert.Null(Update("a.txt").Saved);
            Write("x.tmp", "ignorado");
            Assert.Empty(Update("x.tmp", "nunca-existiu.txt", "a.txt").Changes);
            Assert.Empty(Scan().Changes);
            Directory.Move(source, source + "2"); // unidade desconectada não é exclusão
            Assert.Empty(Update("a.txt").Changes);
        }

        [Fact]
        public void LockedFileIsReportedForRetry()
        {
            string p = Write("a.txt", "antes"); Scan();
            Write("a.txt", "depois");
            using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var e = Update("a.txt");
                Assert.Equal(p, e.Unreadable.Single());
                Assert.Empty(e.Changes);
            }
            Assert.Single(Update("a.txt").Changes);
        }

        [Fact]
        public void InterruptedJournalWriteLosesOnlyThatRecord()
        {
            Write("a.txt", "v0"); Scan();
            Write("a.txt", "v1"); Update("a.txt");
            string log = Directory.GetFiles(Path.Combine(repoPath, "changes")).Single();
            var good = File.ReadAllBytes(log);
            File.WriteAllBytes(log, good.Concat(good.Take(good.Length / 2)).ToArray());
            Write("a.txt", "v2"); Update("a.txt");
            Assert.Equal(new[] { "v2", "v1", "v0" }, With(h => h.Versions(In("a.txt")).Select(v => Text(h.Repo, v.Entry)).ToArray()));
            AssertHealthy();
        }

        [Fact]
        public void OldFormatIsReadAndUpgradedOnFirstChange()
        {
            Write("a.txt", "v0"); Scan();
            string marker = Path.Combine(repoPath, Repository.MarkerFile), id = Repository.ReadId(repoPath);
            File.WriteAllText(marker, File.ReadAllText(marker).Replace("format=2", "format=1"));
            Directory.Delete(Path.Combine(repoPath, "changes"), true);
            Scan();
            Assert.Contains("format=1", File.ReadAllText(marker));
            Write("a.txt", "v1"); Update("a.txt");
            Assert.Contains("format=2", File.ReadAllText(marker));
            Assert.Equal(id, Repository.ReadId(repoPath));
            Assert.Equal(2, With(h => h.Versions(In("a.txt")).Count));
        }

        [Fact]
        public void DamagedStateIsReplacedByAFreshReading()
        {
            Write(@"p\a.txt", "um"); Scan();
            foreach (var f in Directory.GetFiles(repoPath, "m-*.pack", SearchOption.AllDirectories)) File.Delete(f);
            var e = Scan();
            Assert.NotEmpty(e.Warnings);
            Assert.Equal("um", With(h => Text(h.Repo, h.Now().Find(In("p", "a.txt")))));
        }

        [Fact]
        public void PeriodKeepsEnoughToRebuildItsFirstDay()
        {
            var now = new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc);
            Func<int, Snapshot> days = d => new Snapshot { TimeUtc = now.AddDays(-d) };
            var all = new[] { days(400), days(200), days(100), days(1) };
            Assert.Equal(all[1].TimeUtc, new RetentionPolicy { Months = 6 }.Floor(all, now));
            Assert.Equal(all[2].TimeUtc, new RetentionPolicy { Months = 1 }.Floor(all, now));
            Assert.Equal(DateTime.MinValue, new RetentionPolicy { Months = 0 }.Floor(all, now));
            Assert.Equal(DateTime.MinValue, new RetentionPolicy { Months = 24 }.Floor(all, now));
        }

        [Fact]
        public void JournalIsCutInTheMiddleOfADay()
        {
            Write("a.txt", "v0"); Scan();
            for (int i = 1; i <= 4; i++) { Write("a.txt", "v" + i); Update("a.txt"); if (i == 2) Scan(true); }
            using (var viewer = Repository.Open(repoPath))
            {
                var open = new History(viewer); // aberto antes do corte, como a janela do programa
                With(h => { Assert.True(RetentionPolicy.Trim(h.Repo, h.Snapshots.Last().TimeUtc)); h.Repo.CollectGarbage(CancellationToken.None); return 0; });
                With(h => { Assert.False(RetentionPolicy.Trim(h.Repo, h.Snapshots.Last().TimeUtc)); return 0; });
                Write("a.txt", "v5"); Update("a.txt");
                open.Refresh();
                Assert.Equal(new[] { "v5", "v4", "v3", "v2" }, open.Versions(In("a.txt")).Select(v => Text(viewer, v.Entry)));
                Assert.Equal("v5", Text(viewer, open.Now().Find(In("a.txt"))));

                // Corte logo após um ponto de referência: não sobra registro algum naquele dia.
                Scan(true);
                With(h => { Assert.True(RetentionPolicy.Trim(h.Repo, h.Snapshots.Last().TimeUtc)); return 0; });
                Write("a.txt", "v6"); Update("a.txt");
                open.Refresh();
                Assert.Equal(new[] { "v6", "v5" }, open.Versions(In("a.txt")).Select(v => Text(viewer, v.Entry)));
            }
            AssertHealthy();
        }

        [Fact]
        public void SpaceLimitDropsTheOldestVersionsFirst()
        {
            Write("fixo.bin", Random(1_000_000, 50));
            for (int i = 0; i < 6; i++) { Write("a.bin", Random(2_000_000, i)); Scan(true); }
            With(h =>
            {
                var floor = h.Repo.SpaceFloor(7_500_000, out bool fits, CancellationToken.None);
                Assert.True(fits);
                Assert.Equal(h.Snapshots[3].TimeUtc, floor); // 1 MB fixo + 3 versões de 2 MB
                h.Repo.SpaceFloor(1_000_000, out fits, CancellationToken.None);
                Assert.False(fits);
                Assert.True(RetentionPolicy.Trim(h.Repo, floor));
                h.Repo.CollectGarbage(CancellationToken.None, 0.95);
                return 0;
            });
            With(h =>
            {
                Assert.InRange(h.Repo.PackBytes(out _), 6_900_000, 7_500_000);
                Assert.Equal(3, h.Snapshots.Count);
                return 0;
            });
            AssertHealthy();
        }
    }

    /// <summary>Operações ao acaso, comparadas com o que realmente havia no disco a cada momento.</summary>
    public sealed class RandomHistoryTests : BackupFixture
    {
        private static void Collect(Repository repo, string prefix, IEnumerable<Entry> entries, SortedDictionary<string, string> into)
        {
            foreach (var e in entries)
            {
                string name = prefix + e.Name;
                if (!e.IsDirectory) { into[name] = Encoding.UTF8.GetString(repo.ContentBlobs(e).SelectMany(h => repo.Read(h)).ToArray()); continue; }
                into[name + "\\"] = "";
                var inner = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Collect(repo, name + "\\", repo.Children(e), inner);
                foreach (var i in inner) into[i.Key] = i.Value;
                Assert.Equal(inner.Count(i => !i.Key.EndsWith("\\")), e.FileCount);
                Assert.Equal(inner.Sum(i => (long)Encoding.UTF8.GetByteCount(i.Value)), e.Size);
            }
        }

        private SortedDictionary<string, string> OnDisk()
        {
            var d = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [source + "\\"] = "" };
            foreach (var f in Directory.GetDirectories(source, "*", SearchOption.AllDirectories)) d[f + "\\"] = "";
            foreach (var f in Directory.GetFiles(source, "*", SearchOption.AllDirectories)) d[f] = File.ReadAllText(f);
            return d;
        }

        private static void Check(string repository, List<KeyValuePair<DateTime, SortedDictionary<string, string>>> expected)
        {
            using (var repo = Repository.Open(repository))
            {
                var h = new History(repo);
                foreach (var x in expected)
                {
                    var actual = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    Collect(repo, "", h.At(x.Key).Roots(), actual);
                    Assert.Equal(x.Value, actual);
                }
                Assert.Empty(repo.Verify(null, CancellationToken.None));
            }
        }

        [Theory]
        [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
        public void EveryMomentMatchesTheDisk(int seed)
        {
            var random = new Random(seed);
            var expected = new List<KeyValuePair<DateTime, SortedDictionary<string, string>>>();
            using (var repo = Repository.Open(repoPath))
            {
                repo.Lock();
                var history = new History(repo, true);
                Action<bool> scan = renew => new BackupEngine(history, config, null, CancellationToken.None) { Renew = renew }.Scan();
                scan(false);
                for (int step = 0; step < 120; step++)
                {
                    var touched = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    for (int op = random.Next(1, 5); op > 0; op--)
                    {
                        string dir = source;
                        for (int depth = random.Next(4); depth > 0; depth--) dir = Path.Combine(dir, "d" + random.Next(3));
                        string p = Path.Combine(dir, (random.Next(5) == 0 ? "d" : "f") + random.Next(4));
                        int kind = random.Next(10);
                        if (kind < 5)
                        {
                            if (Directory.Exists(p) || dir.Split('\\').Select((x, i) => string.Join("\\", dir.Split('\\').Take(i + 1))).Any(File.Exists)) continue;
                            Directory.CreateDirectory(dir);
                            File.WriteAllText(p, step + "/" + op + new string('é', random.Next(50)));
                        }
                        else if (kind < 7) { if (!File.Exists(p)) continue; File.Delete(p); }
                        else if (kind < 8) { p = dir; if (dir == source || !Directory.Exists(dir)) continue; Directory.Delete(dir, true); }
                        else
                        {
                            string to = Path.Combine(source, "d" + random.Next(4));
                            if (dir == source || !Directory.Exists(dir) || Directory.Exists(to) || File.Exists(to)) continue;
                            p = dir;
                            Directory.Move(dir, to);
                            touched[to] = true;
                        }
                        touched[p] = true;
                    }
                    if (random.Next(12) == 0) scan(random.Next(2) == 0);
                    else Assert.Empty(new BackupEngine(history, config, null, CancellationToken.None).Update(touched));
                    if (random.Next(15) == 0) { repo.CollectGarbage(CancellationToken.None); }
                    expected.Add(new KeyValuePair<DateTime, SortedDictionary<string, string>>(history.LastTime, OnDisk()));
                }
                repo.Flush();
            }
            Check(repoPath, expected);

            // Outro destino que receba tudo mostra exatamente o mesmo.
            string other = Path.Combine(temp, "outro");
            Repository.Create(other);
            using (var from = Repository.Open(repoPath))
            using (var to = Repository.Open(other))
            {
                to.Lock();
                var h = new History(from);
                foreach (var s in Enumerable.Reverse(h.Snapshots)) to.Import(from, s, new HashSet<Hash256>(), (a, b) => { }, CancellationToken.None);
                foreach (var c in Enumerable.Reverse(h.Commits)) to.Import(from, new[] { c }, (a, b) => { }, CancellationToken.None);
            }
            Check(other, expected);
        }
    }
}
