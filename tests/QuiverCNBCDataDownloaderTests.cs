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
 *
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
    public class QuiverCNBCDataDownloaderTests
    {
        private const string Sid = "AAPL R735QTJ8XC9X";
        // An earlier version's row: the advice day left out because it was the upload day
        private const string DeliveredRow = "20261209,,0,Jim Cramer,catalyst";

        private string _root;
        private string _processed;
        private string _output;
        private string _dataFolder;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "quiver-cnbc-tests-" + Guid.NewGuid().ToString("N"));
            _processed = Path.Combine(_root, "processed", "quiver", "cnbc");
            _output = Path.Combine(_root, "output", "quiver", "cnbc");
            Directory.CreateDirectory(Path.Combine(_processed, "universe"));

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
        public void RunAddsNewRowsForTheNextDayAndKeepsTheDeliveredRows()
        {
            Deliver("aapl.csv", DeliveredRow);
            Deliver(Path.Combine("universe", "20261209.csv"), $"{Sid},AAPL,{DeliveredRow[9..]}");

            Run("20261212", "20261209", Advice("Jim Cramer", "catalyst"));
            Run("20261212", "20261211", Advice("Steve Weiss", "bearish", "Sell"));

            CollectionAssert.AreEqual(new[] { DeliveredRow, "20261212,20261211,1,Steve Weiss,bearish" }, Read("aapl.csv"));
            CollectionAssert.AreEqual(new[] { "20261212.csv" }, UniverseFiles());
            CollectionAssert.AreEqual(new[] { $"{Sid},AAPL,20261211,1,Steve Weiss,bearish" }, Read(Path.Combine("universe", "20261212.csv")));
        }

        [Test]
        public void SecondRunOnADayAddsToTheFileTheFirstWrote()
        {
            Run("20261212", "20261210", Advice("Jim Cramer", "catalyst"));
            Publish();

            Run("20261212", "20261211", Advice("Steve Weiss", "bearish", "Sell"));

            CollectionAssert.AreEqual(new[]
            {
                $"{Sid},AAPL,20261210,0,Jim Cramer,catalyst",
                $"{Sid},AAPL,20261211,1,Steve Weiss,bearish"
            }, Read(Path.Combine("universe", "20261212.csv")));
        }

        [Test]
        public void RunWritesNothingWhenEveryRowIsDelivered()
        {
            Deliver("aapl.csv", DeliveredRow);

            Run("20261212", "20261209", Advice("Jim Cramer", "catalyst"));

            Assert.IsFalse(File.Exists(Path.Combine(_output, "aapl.csv")));
            CollectionAssert.IsEmpty(UniverseFiles());
        }

        [Test]
        public void LiveGetsWhatABacktestGetsAndNothingBeforeItWasFetched()
        {
            var timeProvider = new ManualTimeProvider(new DateTime(2026, 12, 11, 6, 0, 0));
            var live = CreateLiveEnumerator(new DateTime(2026, 12, 10, 12, 0, 0), timeProvider);
            var received = ReadLive(live);

            // The day's run, then a second run later that day with another advice
            Run("20261212", "20261210", Advice("Jim Cramer", "catalyst"));
            Publish();
            timeProvider.SetCurrentTimeUtc(new DateTime(2026, 12, 11, 7, 30, 0));
            received.AddRange(ReadLive(live));
            Run("20261212", "20261211", Advice("Steve Weiss", "bearish", "Sell"));
            Publish();
            timeProvider.SetCurrentTimeUtc(new DateTime(2026, 12, 11, 15, 30, 0));
            received.AddRange(ReadLive(live));
            timeProvider.SetCurrentTimeUtc(new DateTime(2026, 12, 12, 1, 0, 0));
            received.AddRange(ReadLive(live));

            // Both reach live together at the start of the day after the runs, when a backtest gets them
            CollectionAssert.AreEqual(new[] { "20261212 00:00: Jim Cramer, Steve Weiss" }, received);
        }

        private void Run(string availableDate, string adviceDate, params string[] advice)
        {
            using var downloader = new QuiverCNBCDataDownloader(Path.Combine(_root, "output"), Path.Combine(_root, "processed"), "token");
            downloader.AddFetched($"[{string.Join(",", advice)}]", Parse(adviceDate));
            Assert.IsTrue(downloader.Flush(Parse(availableDate)));
            Assert.IsTrue(downloader.ProcessUniverse(Parse(availableDate)));
        }

        private static DateTime Parse(string date) => DateTime.ParseExact(date, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

        private void Deliver(string name, params string[] lines) => File.WriteAllLines(Path.Combine(_processed, name), lines);

        /// <summary>
        /// Moves the run's files where live algorithms and the next run read them
        /// </summary>
        private void Publish()
        {
            var live = Path.Combine(_root, "data", "alternative", "quiver", "cnbc");
            foreach (var path in Directory.GetFiles(_output, "*.csv", SearchOption.AllDirectories))
            {
                var name = Path.GetRelativePath(_output, path);
                foreach (var target in new[] { Path.Combine(_processed, name), Path.Combine(live, name) })
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(path, target, true);
                }
                File.Delete(path);
            }
        }

        private string[] Read(string name) => File.ReadAllLines(Path.Combine(_output, name));

        private string[] UniverseFiles()
        {
            var universe = Path.Combine(_output, "universe");
            return Directory.Exists(universe) ? Directory.GetFiles(universe).Select(Path.GetFileName).OrderBy(x => x).ToArray() : [];
        }

        private static string Advice(string traders, string notes, string direction = "Buy") =>
            $$"""{"Ticker": "AAPL", "Traders": "{{traders}}", "Notes": "{{notes}}", "Direction": "{{direction}}"}""";

        private static IEnumerator<BaseData> CreateLiveEnumerator(DateTime algorithmStart, ITimeProvider timeProvider)
        {
            var symbol = Symbol.Create("QuiverCNBCsUniverse", SecurityType.Base, Market.USA);
            var config = new SubscriptionDataConfig(typeof(QuiverCNBCsUniverse), symbol, Resolution.Daily, TimeZones.Utc, TimeZones.Utc, false, false, false);
            var security = new Security(symbol, SecurityExchangeHours.AlwaysOpen(TimeZones.Utc), new Cash(Currencies.USD, 0, 1),
                SymbolProperties.GetDefault(Currencies.USD), ErrorCurrencyConverter.Instance, RegisteredSecurityDataTypesProvider.Null, new SecurityCache());
            var request = new SubscriptionRequest(true, null, security, config, algorithmStart, algorithmStart.AddDays(5));
            return new LiveCustomDataSubscriptionEnumeratorFactory(timeProvider, null).CreateEnumerator(request, new DefaultDataProvider());
        }

        /// <summary>
        /// The selections live gets now, each as its end time and the traders on its rows
        /// </summary>
        private static List<string> ReadLive(IEnumerator<BaseData> live)
        {
            List<string> received = [];
            while (live.MoveNext() && live.Current != null)
            {
                var selection = (BaseDataCollection)live.Current;
                received.Add($"{selection.EndTime:yyyyMMdd HH:mm}: " +
                    string.Join(", ", selection.Data.Cast<QuiverCNBCsUniverse>().Select(x => x.Traders).OrderBy(x => x)));
            }
            return received;
        }
    }
}
