using System.ComponentModel;
using System.Runtime.InteropServices;
using HSMDatabase.AccessManager.TableBatches;
using HSMDatabase.LevelDB.Sealed;
using HSMDatabase.LevelDB.TableBatches;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace HSMDatabase.LevelDB.Tests.TableBatchTests
{
    // The store's part of the removal of table sensors and root products (#1850 part 4d): the record of removals (durable,
    // never written over unread, cleared mark by mark) and the removal of a product's folder whole (test 7 of the design).
    public sealed partial class TableBatchDatabaseTests
    {
        // === The record of removals ===

        [Fact]
        public void The_record_of_removals_survives_a_restart_as_marks_of_an_earlier_run_and_clears_only_the_same_mark()
        {
            var (s1, s2, root) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var store = Open();

            store.MarkRemoved([(_product, s1), (Guid.Empty, s2)], [root]);
            var expected = new List<TableRemoval> { new(root, null, false) };
            expected.AddRange(new[] { new TableRemoval(_product, s1, false), new TableRemoval(Guid.Empty, s2, false) }.OrderBy(m => m.SensorId));
            Assert.Equal(expected, store.GetRemovals());

            // Confirmed in memory only: Ready from then on; an id without a mark is skipped.
            store.ConfirmRemoved([s1, Guid.NewGuid()], []);
            Assert.Equal([true, false, false], new[] { store.GetRemovals().Single(m => m.SensorId == s1), store.GetRemovals().Single(m => m.SensorId == s2),
                store.GetRemovals().Single(m => m.SensorId is null) }.Select(m => m.Ready));
            store.Dispose();

            // Read back as marks of an earlier run.
            store = Open();
            var earlier = store.GetRemovals();
            Assert.All(earlier, m => Assert.True(m.Earlier));
            Assert.Equal(3, earlier.Count);

            // Marked again in this run: a sensor whose product the call does not know keeps the product named before; one
            // whose product was not known gets it.
            store.MarkRemoved([(Guid.Empty, s1), (_product, s2)], []);
            Assert.Contains(new TableRemoval(_product, s1, false), store.GetRemovals());
            Assert.Contains(new TableRemoval(_product, s2, false), store.GetRemovals());

            // Clearing the marks of the earlier run read before: the sensors marked again in this run keep their new marks.
            store.ClearRemovals(earlier);
            Assert.Equal(new[] { new TableRemoval(_product, s1, false), new TableRemoval(_product, s2, false) }.OrderBy(m => m.SensorId), store.GetRemovals().OrderBy(m => m.SensorId));
            store.Dispose();

            store = Open();
            Assert.Equal(new[] { new TableRemoval(_product, s1, true), new TableRemoval(_product, s2, true) }.OrderBy(m => m.SensorId), store.GetRemovals().OrderBy(m => m.SensorId));

            // Emptied: the file goes.
            store.ClearRemovals(store.GetRemovals());
            Assert.Empty(store.GetRemovals());
            Assert.False(File.Exists(RemovedPath()));
        }

        [Fact]
        public void A_removal_is_found_by_its_sensor_or_its_product_as_it_is_now()
        {
            var (sensor, root) = (Guid.NewGuid(), Guid.NewGuid());
            var store = Open();

            Assert.Null(store.FindRemoval(new TableRemoval(_product, sensor, false)));

            store.MarkRemoved([(_product, sensor)], [root]);
            var mark = new TableRemoval(_product, sensor, false);
            Assert.Equal(mark, store.FindRemoval(mark));
            Assert.Equal(new TableRemoval(root, null, false), store.FindRemoval(new TableRemoval(root, null, true)));

            // The mark as it is now: confirmed since, it is no longer the mark read before.
            store.ConfirmRemoved([sensor], []);
            Assert.NotEqual(mark, store.FindRemoval(mark));
            Assert.Equal(mark with { Confirmed = true }, store.FindRemoval(mark));

            store.ClearRemovals([mark with { Confirmed = true }]);
            Assert.Null(store.FindRemoval(mark));
            store.Dispose();
        }

        [Fact]
        public void A_record_of_removals_that_cannot_be_read_is_a_fault_at_every_call_until_it_reads_and_is_never_written_over()
        {
            var sensor = Guid.NewGuid();
            var store = Open();
            store.MarkRemoved([(_product, sensor)], []);
            store.Dispose();

            // A line that is not a removal is skipped (logged), the others read.
            File.AppendAllText(RemovedPath(), "X not a removal\n");

            // Nothing is taken as removed while the record is not known, and nothing is written over it.
            store = Open();
            store.ReadRemovedLines = path => throw new IOException("the file is held by another process");
            Assert.Throws<TableBatchStoreException>(() => store.GetRemovals());
            Assert.Throws<TableBatchStoreException>(() => store.MarkRemoved([(_product, Guid.NewGuid())], []));
            Assert.Throws<TableBatchStoreException>(() => store.GetRemovals());
            Assert.Contains($"S {sensor:N} {_product:N}", File.ReadAllText(RemovedPath()));
            store.ReadRemovedLines = File.ReadAllLines;

            Assert.Equal([new TableRemoval(_product, sensor, true)], store.GetRemovals());

            var other = Guid.NewGuid();
            store.MarkRemoved([(_product, other)], []);
            Assert.Equal(2, store.GetRemovals().Count);
            Assert.DoesNotContain("X not a removal", File.ReadAllText(RemovedPath()));
        }

        [Fact]
        public void A_record_of_removals_whose_write_fails_changes_nothing()
        {
            var store = Open();
            var sensor = Guid.NewGuid();
            store.MarkRemoved([(_product, sensor)], []);

            store.Checkpoint = p => { if (p == "removals-writing") throw new IOException("disk full"); };
            Assert.Throws<TableBatchStoreException>(() => store.MarkRemoved([(_product, Guid.NewGuid())], []));
            Assert.Throws<TableBatchStoreException>(() => store.ClearRemovals(store.GetRemovals()));
            store.Checkpoint = null;

            Assert.Equal([new TableRemoval(_product, sensor, false)], store.GetRemovals());
            store.Dispose();
            Assert.Equal([new TableRemoval(_product, sensor, true)], Open().GetRemovals());
        }


        // === RemoveProduct (design test 7) ===

        [Fact]
        public void A_removed_product_reads_as_absent_refuses_writes_and_its_folder_is_renamed_and_deleted_while_another_product_stays()
        {
            var other = Guid.NewGuid();
            var store = Open();
            store.WriteHour(_product, Commit(Week0), TwoParts());
            store.WriteHour(_product, Commit(Week0 + Week), TwoParts());
            store.WriteHour(other, Commit(Week0), TwoParts());
            var otherBatches = store.ReadSensor(other, _sensorA, 1, [Week0]);
            var folder = Path.Combine(_root, TableBatchDatabase.FolderName, _product.ToString("N"));
            Assert.True(store.OpenDatabases > 0);

            store.RemoveProduct(_product);

            Assert.False(Directory.Exists(folder));
            Assert.Empty(Directory.GetDirectories(Path.Combine(_root, TableBatchDatabase.FolderName), $"{_product:N}*"));
            Assert.Equal([other], store.GetProducts());

            // Reads find nothing, as for a product without a folder; writes are refused and create nothing.
            Assert.Empty(store.GetHours(_product));
            Assert.Empty(store.GetWeeks(_product));
            Assert.Null(store.GetPlacement(_product, _sensorA));
            Assert.Empty(store.ReadSensor(_product, _sensorA, 1, [Week0]));
            Assert.Equal(0, store.GetGeneration(_product));
            Assert.Throws<TableBatchStoreException>(() => store.WriteHour(_product, Commit(Week0 + 2 * Week), TwoParts()));
            Assert.Throws<TableBatchStoreException>(() => store.SetPlacement(_product, _sensorA, new TablePlacement(1, Week0)));
            Assert.False(Directory.Exists(folder));

            // Another product is as it was; a repeat of the removal does nothing.
            Assert.Equal(otherBatches.Select(b => b.Batch), store.ReadSensor(other, _sensorA, 1, [Week0]).Select(b => b.Batch));
            store.RemoveProduct(_product);
            Assert.Equal([other], store.GetProducts());

            // The next run: the product is absent, nothing of it comes back.
            store.Dispose();
            store = Open();
            Assert.Equal([other], store.GetProducts());
            Assert.Empty(store.GetHours(_product));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_removed_products_folder_left_by_a_crash_or_a_failed_delete_is_never_listed_and_the_next_run_deletes_it(bool crash)
        {
            var store = Open();
            store.WriteHour(_product, Commit(Week0), TwoParts());
            var products = Path.Combine(_root, TableBatchDatabase.FolderName);

            if (crash)
            {
                store.Checkpoint = p => { if (p == "product-renamed") throw new CheckpointException(p); };
                Assert.Throws<CheckpointException>(() => store.RemoveProduct(_product));
                store.CloseWithoutFlush();
            }
            else
            {
                store.DeleteFolder = path => throw new IOException("a file is held open");
                store.RemoveProduct(_product);
                Assert.Empty(store.GetProducts());
                store.Dispose();
            }

            var left = Assert.Single(Directory.GetDirectories(products));
            Assert.StartsWith(_product.ToString("N") + TableBatchDatabase.RemovedFolderSuffix, Path.GetFileName(left));

            store = Open();
            Assert.Empty(store.GetProducts());
            Assert.Empty(Directory.GetDirectories(products));
            Assert.Empty(store.GetHours(_product));
        }

        [Fact]
        public void A_product_removal_waits_for_a_read_that_holds_one_of_its_databases_and_the_read_completes()
        {
            var store = Open();
            store.WriteHour(_product, Commit(Week0), TwoParts());

            using var holding = new ManualResetEventSlim();
            using var removeWaiting = new ManualResetEventSlim();
            var gate = new ManualResetEventSlim(); // not disposed: a thread of a failed test may still wait on it
            store.Checkpoint = p =>
            {
                if (p == "read-holding")
                {
                    holding.Set();
                    gate.Wait();
                }
                else if (p == "product-remove-waiting")
                    removeWaiting.Set();
            };

            var read = StartLong(() => store.ReadSensor(_product, _sensorA, 1, [Week0]));
            Assert.True(holding.Wait(Bound), "the read holds the week database");
            var remove = StartLong(() => store.RemoveProduct(_product));
            Assert.True(removeWaiting.Wait(Bound), "the removal waits for the read");
            gate.Set();

            Assert.True(read.Wait(Bound));
            Assert.Equal(2, read.Result.Count);
            Assert.True(remove.Wait(Bound));
            store.Checkpoint = null;

            Assert.False(Directory.Exists(Path.Combine(_root, TableBatchDatabase.FolderName, _product.ToString("N"))));
            Assert.Equal(0, store.OpenDatabases);
        }

        // #1998: right after the databases of a removed product closed, a file watcher or a scanner of the machine holds a
        // file or a folder of the product's folder for a moment, and on Windows a folder is not renamed while any handle in it
        // is open, whatever it shares. The rename is retried as DurableFile.Rename is (#1883); the pause seam lets the holder
        // let go at a known attempt, so nothing here depends on the clock. Linux renames a folder over open handles and
        // retries nothing: the tests are skipped there.
        [OnlyOnWindowsTheory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_removed_products_folder_that_another_process_holds_a_file_or_a_folder_of_is_renamed_once_it_lets_go(bool folderHeld)
        {
            // The pause seam is the store's for the retries of an open too: one in the setup is slept as it would be, not counted.
            var removing = false;
            SafeFileHandle holder = null;
            var pauses = 0;
            var store = Open(pause: pause =>
            {
                if (!removing)
                {
                    Thread.Sleep(pause);
                    return;
                }

                pauses++;

                if (pauses == 2)
                    holder.Dispose();
                else if (pauses > 2)
                    Thread.Sleep(pause);
            });

            store.WriteHour(_product, Commit(Week0), TwoParts());

            var folder = Path.Combine(_root, TableBatchDatabase.FolderName, _product.ToString("N"));
            var hours = Path.Combine(folder, TableBatchDatabase.HoursName);

            using (holder = HoldAsAWatcherDoes(folderHeld ? hours : Path.Combine(hours, "CURRENT"), folder: folderHeld))
            {
                var failures = store.Statistics.WriteFailures;
                removing = true;
                store.RemoveProduct(_product);

                Assert.False(Directory.Exists(folder));
                Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(folder), $"{_product:N}*"));
                Assert.Empty(store.GetProducts());
                Assert.Equal(0, store.OpenDatabases);

                // The first two attempts failed while the holder had the folder; none is counted.
                Assert.True(pauses >= 2, $"{pauses} pauses");
                Assert.Equal(failures, store.Statistics.WriteFailures);
            }
        }

        [OnlyOnWindowsFact]
        public void A_removed_products_folder_held_past_the_last_retry_stays_under_its_name_is_counted_and_the_next_call_removes_it()
        {
            var pauses = new List<TimeSpan>();
            var store = Open(pause: pauses.Add);
            store.WriteHour(_product, Commit(Week0), TwoParts());

            var folder = Path.Combine(_root, TableBatchDatabase.FolderName, _product.ToString("N"));
            var failures = store.Statistics.WriteFailures;

            using (HoldAsAWatcherDoes(Path.Combine(folder, TableBatchDatabase.HoursName), folder: true))
            {
                // Every pause from here is the removal's: an open's retry may have taken one before.
                var before = pauses.Count;
                var error = Assert.Throws<TableBatchStoreException>(() => store.RemoveProduct(_product));

                // The error of the last attempt, past every pause, and inside it the Windows error with its text.
                Assert.StartsWith($"The folder of the removed product {_product} could not be renamed for its delete: " +
                                  $"Could not rename {folder} to {folder}{TableBatchDatabase.RemovedFolderSuffix}", error.Message);
                var code = Assert.IsType<Win32Exception>(Assert.IsType<IOException>(error.InnerException).InnerException).NativeErrorCode;
                Assert.Contains(code, new[] { 5, 32 });
                Assert.EndsWith($"(error {code})", error.Message);
                Assert.Equal(DurableFile.RenameRetryPauses, pauses.Skip(before));
            }

            Assert.Equal(failures + 1, store.Statistics.WriteFailures);

            // The product's folder stays as it was, under its own name: still listed (the listing looks at folders), while a
            // read finds nothing of the product in this run. The next call, as the pass of a later hour makes it, removes it.
            Assert.True(Directory.Exists(folder));
            Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(folder), $"{_product:N}{TableBatchDatabase.RemovedFolderSuffix}*"));
            Assert.Equal([_product], store.GetProducts());
            Assert.Empty(store.GetHours(_product));

            store.RemoveProduct(_product);

            Assert.False(Directory.Exists(folder));
            Assert.Empty(store.GetProducts());
            Assert.Equal(failures + 1, store.Statistics.WriteFailures);
        }

        // A handle that shares everything, as a file watcher or a scanner opens what it reads: a folder (FILE_FLAG_BACKUP_SEMANTICS,
        // .NET has no option for it) or a file.
        private static SafeFileHandle HoldAsAWatcherDoes(string path, bool folder)
        {
            var handle = CreateFileW(path, 0x80000000 /* GENERIC_READ */, 7 /* read, write and delete shared */, IntPtr.Zero, 3 /* OPEN_EXISTING */,
                folder ? 0x02000000u /* FILE_FLAG_BACKUP_SEMANTICS */ : 0x80u /* FILE_ATTRIBUTE_NORMAL */, IntPtr.Zero);

            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, path);
            }

            return handle;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        private string RemovedPath() => Path.Combine(_root, TableBatchDatabase.FolderName, TableBatchDatabase.RemovedName);

        private sealed class OnlyOnWindowsFactAttribute : FactAttribute
        {
            public OnlyOnWindowsFactAttribute()
            {
                if (!OperatingSystem.IsWindows())
                    Skip = "Windows only: there a handle of a file or a folder in the product's folder blocks its rename; on Linux " +
                           "rename(2) moves a folder over open handles, so the error this retry cures cannot be made";
            }
        }

        private sealed class OnlyOnWindowsTheoryAttribute : TheoryAttribute
        {
            public OnlyOnWindowsTheoryAttribute()
            {
                if (!OperatingSystem.IsWindows())
                    Skip = "Windows only: there a handle of a file or a folder in the product's folder blocks its rename; on Linux " +
                           "rename(2) moves a folder over open handles, so the error this retry cures cannot be made";
            }
        }
    }
}
