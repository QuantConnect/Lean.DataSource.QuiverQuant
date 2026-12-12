/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.UniverseSelection;
using QuantConnect.DataProcessing;
using QuantConnect.DataSource;
using QuantConnect.Lean.Engine.DataFeeds;
using QuantConnect.Lean.Engine.DataFeeds.Enumerators.Factories;
using QuantConnect.Securities;

namespace QuantConnect.DataLibrary.Tests
{
    [TestFixture]
    public class QuiverInsiderTradingDataDownloaderTests
    {
        private const string Row = "P,150.25,100,500,A,D,John Smith,CEO,T,T,F,F";
        // Written before the Name column was added
        private const string LegacyRow = "P,150.25,100,500,A,D,CEO,T,T,F,F";

        private string _root;
        private string _processedUniverse;
        private string _outputUniverse;
        private string _dataFolder;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "quiver-insider-tests-" + Guid.NewGuid().ToString("N"));
            _processedUniverse = Path.Combine(_root, "processed", "quiver", "insidertrading", "universe");
            _outputUniverse = Path.Combine(_root, "output", "quiver", "insidertrading", "universe");
            Directory.CreateDirectory(_processedUniverse);

            var mapFiles = Path.Combine(_root, "data", "equity", "usa", "map_files");
            Directory.CreateDirectory(mapFiles);
            using (var zip = ZipFile.Open(Path.Combine(mapFiles, "map_files_20261201.zip"), ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("aapl.csv").Open()))
            {
                writer.Write("19980102,aapl,Q\n20501231,aapl,Q\n");
            }

            _dataFolder = Config.Get("data-folder");
            Config.Set("data-folder", Path.Combine(_root, "data"));
            Config.Set("map-file-provider-lookup-date", "20261201");
            Globals.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            Config.Set("data-folder", _dataFolder);
            Config.Set("map-file-provider-lookup-date", string.Empty);
            Globals.Reset();
            Directory.Delete(_root, true);
        }

        [Test]
        public void PublishesOnlyRowsNoUniverseFileHoldsInThePublicationDateFile()
        {
            // Published before the Name column was added
            File.WriteAllLines(Path.Combine(_processedUniverse, "20261209.csv"), new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261208,{LegacyRow}"
            });
            // Published before upload date columns existed: in the file of its upload date
            File.WriteAllLines(Path.Combine(_processedUniverse, "20261210.csv"), new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261209,{Row}"
            });
            // Published the day after its upload date
            File.WriteAllLines(Path.Combine(_processedUniverse, "20261211.csv"), new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261208,{Row},20261210"
            });

            var downloader = CreateDownloader(
                $"20261209,,20261208,{LegacyRow}",
                $"20261210,,20261209,{Row}",
                $"20261210,,20261208,{Row}",
                // Saved by an earlier run that could not publish it
                $"20261211,,20261210,{Row}");
            downloader.AddFetched("AAPL", $"20261212,,20261211,{Row}");
            Assert.IsTrue(downloader.Flush());

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 12, 7, 10, 0)));

            CollectionAssert.AreEqual(new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261210,{Row},20261211",
                $"AAPL R735QTJ8XC9X,AAPL,,20261211,{Row},20261212"
            }, File.ReadAllLines(Path.Combine(_outputUniverse, "20261212.csv")));
        }

        [Test]
        public void PublishesARowSavedBeforeTheNameColumnWithAnEmptyName()
        {
            var downloader = CreateDownloader($"20261211,,20261210,{LegacyRow}");

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 12, 7, 10, 0)));

            var lines = File.ReadAllLines(Path.Combine(_outputUniverse, "20261212.csv"));
            CollectionAssert.AreEqual(new[] { "AAPL R735QTJ8XC9X,AAPL,,20261210,P,150.25,100,500,A,D,,CEO,T,T,F,F,20261211" }, lines);
            var result = (QuiverInsiderTradingUniverse)new QuiverInsiderTradingUniverse().Reader(null, lines[0], new DateTime(2026, 12, 12), false);
            Assert.AreEqual(string.Empty, result.Name);
            Assert.AreEqual("CEO", result.OfficerTitle);
            Assert.AreEqual(true, result.IsDirector);
            Assert.AreEqual(true, result.IsOfficer);
            Assert.AreEqual(false, result.IsOther);
            Assert.AreEqual(new DateTime(2026, 12, 11), result.FileDate);
            Assert.AreEqual(new DateTime(2026, 12, 10), result.Date);
        }

        [TestCase(false, TestName = "SecondRunOnTheSameDayLeavesTheDayFileAndTheNextDayPublishesItsRows")]
        [TestCase(true, TestName = "RunOnADayAnEarlierVersionPublishedLeavesTheDayFileAndTheNextDayPublishesItsRows")]
        public void RunOnAPublishedDayLeavesTheDayFileAndTheNextDayPublishesItsRows(bool earlierVersionFile)
        {
            File.WriteAllLines(Path.Combine(_processedUniverse, "20261212.csv"), new[]
            {
                earlierVersionFile ? $"AAPL R735QTJ8XC9X,AAPL,,20261211,{LegacyRow}" : $"AAPL R735QTJ8XC9X,AAPL,,20261210,{Row},20261211"
            });
            var downloader = CreateDownloader(
                $"20261211,,20261210,{Row}",
                $"20261212,,20261211,{LegacyRow}",
                $"20261212,,20261212,{Row}");

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 12, 15, 0, 0)));
            CollectionAssert.IsEmpty(Directory.GetFiles(_outputUniverse));

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 13, 7, 10, 0)));
            CollectionAssert.AreEquivalent(new[] { "20261213.csv" }, Directory.GetFiles(_outputUniverse).Select(Path.GetFileName));
            CollectionAssert.AreEqual(
                earlierVersionFile
                    ? new[] { $"AAPL R735QTJ8XC9X,AAPL,,20261210,{Row},20261211", $"AAPL R735QTJ8XC9X,AAPL,,20261212,{Row},20261212" }
                    : new[] { "AAPL R735QTJ8XC9X,AAPL,,20261211,P,150.25,100,500,A,D,,CEO,T,T,F,F,20261212", $"AAPL R735QTJ8XC9X,AAPL,,20261212,{Row},20261212" },
                File.ReadAllLines(Path.Combine(_outputUniverse, "20261213.csv")));
        }

        [Test]
        public void WritesNoFileWhenEveryRowIsPublished()
        {
            File.WriteAllLines(Path.Combine(_processedUniverse, "20261211.csv"), new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261210,{Row},20261211"
            });
            File.WriteAllLines(Path.Combine(_processedUniverse, "20261212.csv"), new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261211,{Row},20261212"
            });

            var downloader = CreateDownloader($"20261211,,20261210,{Row}", $"20261212,,20261211,{Row}");

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 13, 7, 10, 0)));

            CollectionAssert.IsEmpty(Directory.GetFiles(_outputUniverse));
        }

        [Test]
        public void SkipsTheUniverseWithoutMapFiles()
        {
            Directory.Delete(Path.Combine(_root, "data", "equity"), true);
            var downloader = CreateDownloader($"20261211,,20261210,{Row}");

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 12, 7, 10, 0)));

            CollectionAssert.IsEmpty(Directory.GetFiles(_outputUniverse));
        }

        [TestCase(false, TestName = "LiveGetsTheRowsOfASecondRunOnTheSameDayTheNextDay")]
        [TestCase(true, TestName = "LiveGetsTheRowsOfARunOnADayAnEarlierVersionPublishedTheNextDay")]
        public void LiveGetsTheRowsOfARunOnAPublishedDayTheNextDay(bool earlierVersionFile)
        {
            var algorithmStart = new DateTime(2026, 12, 11, 23, 0, 0);
            var timeProvider = new ManualTimeProvider(new DateTime(2026, 12, 12, 7, 30, 0));
            var downloader = CreateDownloader($"20261212,,20261211,{Row}");
            if (earlierVersionFile)
            {
                // Earlier versions write the rows in the file of their upload date, without the upload date column
                File.WriteAllLines(Path.Combine(_outputUniverse, "20261212.csv"), new[] { $"AAPL R735QTJ8XC9X,AAPL,,20261211,{Row}" });
            }
            else
            {
                Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 12, 7, 10, 0)));
            }
            Deploy();

            var live = CreateLiveEnumerator(algorithmStart, timeProvider);
            var received = ReadLive(live);

            downloader.AddFetched("AAPL", $"20261212,,20261212,{Row}");
            Assert.IsTrue(downloader.Flush());
            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 12, 15, 0, 0)));
            Deploy();
            timeProvider.SetCurrentTimeUtc(new DateTime(2026, 12, 12, 15, 30, 0));
            received.AddRange(ReadLive(live));

            // An algorithm that starts after the second run gets the same single selection
            var lateLive = CreateLiveEnumerator(algorithmStart, timeProvider);
            CollectionAssert.AreEqual(new[] { "20261212 00:00: 20261211" }, ReadLive(lateLive));

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 13, 0, 40, 0)));
            Deploy();
            timeProvider.SetCurrentTimeUtc(new DateTime(2026, 12, 13, 1, 0, 0));
            received.AddRange(ReadLive(live));

            CollectionAssert.AreEqual(new[] { "20261212 00:00: 20261211", "20261213 00:00: 20261212" }, received);
        }

        [Test]
        public void UniverseReaderFallsBackToTheUploadDateOfARowPublishedLater()
        {
            var factory = new QuiverInsiderTradingUniverse();
            var line = $"AAPL R735QTJ8XC9X,AAPL,,,{Row},20261211";

            var result = (QuiverInsiderTradingUniverse)factory.Reader(null, line, new DateTime(2026, 12, 12), false);

            Assert.AreEqual(new DateTime(2026, 12, 11), result.Time);
            Assert.AreEqual(new DateTime(2026, 12, 12), result.EndTime);
            Assert.AreEqual(new DateTime(2026, 12, 11), result.FileDate);
            Assert.AreEqual(new DateTime(2026, 12, 10), result.Date);
            Assert.AreEqual("John Smith", result.Name);
            Assert.AreEqual(false, result.IsOther);
        }

        private TestDownloader CreateDownloader(params string[] savedLines)
        {
            File.WriteAllLines(Path.Combine(_root, "processed", "quiver", "insidertrading", "aapl.csv"), savedLines);
            return new TestDownloader(Path.Combine(_root, "output"), Path.Combine(_root, "processed"));
        }

        /// <summary>
        /// Moves the written universe files where live algorithms and the next run read them
        /// </summary>
        private void Deploy()
        {
            var liveUniverse = Path.Combine(_root, "data", "alternative", "quiver", "insidertrading", "universe");
            Directory.CreateDirectory(liveUniverse);
            foreach (var filePath in Directory.GetFiles(_outputUniverse))
            {
                File.Copy(filePath, Path.Combine(_processedUniverse, Path.GetFileName(filePath)), true);
                File.Copy(filePath, Path.Combine(liveUniverse, Path.GetFileName(filePath)), true);
                File.Delete(filePath);
            }
        }

        private static IEnumerator<BaseData> CreateLiveEnumerator(DateTime algorithmStart, ITimeProvider timeProvider)
        {
            var symbol = Symbol.Create("QuiverInsiderTradingUniverse", SecurityType.Base, Market.USA);
            var config = new SubscriptionDataConfig(typeof(QuiverInsiderTradingUniverse), symbol, Resolution.Daily, TimeZones.Utc, TimeZones.Utc, false, false, false);
            var security = new Security(symbol, SecurityExchangeHours.AlwaysOpen(TimeZones.Utc), new Cash(Currencies.USD, 0, 1),
                SymbolProperties.GetDefault(Currencies.USD), ErrorCurrencyConverter.Instance, RegisteredSecurityDataTypesProvider.Null, new SecurityCache());
            var request = new SubscriptionRequest(true, null, security, config, algorithmStart, algorithmStart.AddDays(2));
            return new LiveCustomDataSubscriptionEnumeratorFactory(timeProvider, null).CreateEnumerator(request, new DefaultDataProvider());
        }

        /// <summary>
        /// Reads the selections live gets now, each as its end time followed by the dates of its rows
        /// </summary>
        private static List<string> ReadLive(IEnumerator<BaseData> live)
        {
            List<string> received = [];
            while (live.MoveNext() && live.Current != null)
            {
                var selection = (BaseDataCollection)live.Current;
                received.Add(string.Join(" ", selection.Data.Cast<QuiverInsiderTradingUniverse>().Select(data => $"{data.Date:yyyyMMdd}").Prepend($"{selection.EndTime:yyyyMMdd HH:mm}:")));
            }
            return received;
        }

        private class TestDownloader : QuiverInsiderTradingDataDownloader
        {
            public TestDownloader(string destinationFolder, string processedDataDirectory)
                : base(destinationFolder, processedDataDirectory, "token")
            {
            }

            /// <summary>
            /// Adds rows as <see cref="QuiverInsiderTradingDataDownloader.Run"/> does after fetching them
            /// </summary>
            public void AddFetched(string ticker, params string[] lines)
            {
                _insiderTradingByTicker[ticker] = [.. lines];
            }
        }
    }
}
