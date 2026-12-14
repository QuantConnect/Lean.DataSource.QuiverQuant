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
using System.IO;
using System.IO.Compression;
using System.Linq;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using QuantConnect.Configuration;
using QuantConnect.DataProcessing;

namespace QuantConnect.DataLibrary.Tests
{
    [TestFixture]
    public class QuiverCongressDataDownloaderTests
    {
        private const string Sid = "AAPL R735QTJ8XC9X";

        private string _root;
        private string _processed;
        private string _output;
        private string _dataFolder;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "quiver-congress-tests-" + Guid.NewGuid().ToString("N"));
            _processed = Path.Combine(_root, "processed", "quiver", "congresstrading");
            _output = Path.Combine(_root, "output", "quiver", "congresstrading");

            var data = Path.Combine(_root, "data");
            var mapFiles = Path.Combine(data, "equity", "usa", "map_files");
            Directory.CreateDirectory(mapFiles);
            using (var zip = ZipFile.Open(Path.Combine(mapFiles, "map_files_20261201.zip"), ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("aapl.csv").Open()))
            {
                writer.Write("19980102,aapl,Q\n20501231,aapl,Q\n");
            }

            var marketHours = FindLeanMarketHours();
            if (marketHours == null)
            {
                Assert.Ignore("Needs Lean's Data/market-hours next to this repository");
            }
            Directory.CreateDirectory(Path.Combine(data, "market-hours"));
            File.Copy(marketHours, Path.Combine(data, "market-hours", "market-hours-database.json"));

            _dataFolder = Config.Get("data-folder");
            Config.Set("data-folder", data);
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
        public void FirstBuildDatesTradesTheTradingDayAfterTheirFiling()
        {
            // Quiver reset the upload and last modified times of both trades in a bulk re-modification
            Process("20261214",
                Trade("2026-11-06", "2025-05-20", "2025-05-20", "Jane Doe"),
                Trade("2026-11-25", "2025-05-20", "2025-05-20", "John Roe"));

            // A Friday filing is dated Monday; the day before Thanksgiving is dated the Friday after it
            CollectionAssert.AreEqual(new[]
            {
                Line("20261109", "20261109", "20261106", "Jane Doe"),
                Line("20261127", "20261127", "20261125", "John Roe")
            }, Read(_output, "aapl.csv"));
            CollectionAssert.AreEqual(new[] { "20261109.csv", "20261127.csv" }, UniverseFiles(_output));
        }

        [Test]
        public void DailyRunDatesNewTradesWithItselfAndKeepsTheDeliveredRows()
        {
            Deliver("aapl.csv", Line("20261209", "20261208", "20261205", "Jane Doe"));
            Deliver(Path.Combine("universe", "20261209.csv"), $"{Sid},AAPL,{Row("20261208", "20261205", "Jane Doe")}");

            Process("20261211",
                // Delivered, then re-modified and re-uploaded by Quiver: it stays where it was
                Trade("2026-12-05", "2026-12-10", "2026-12-10", "Jane Doe"),
                // Uploaded after the last delivered day: live first gets it with this run
                Trade("2026-12-09", "2026-12-10", "2026-12-10", "John Roe"));

            CollectionAssert.AreEqual(new[]
            {
                Line("20261209", "20261208", "20261205", "Jane Doe"),
                Line("20261211", "20261210", "20261209", "John Roe")
            }, Read(_output, "aapl.csv"));
            CollectionAssert.AreEqual(new[] { "20261211.csv" }, UniverseFiles(_output));
            CollectionAssert.AreEqual(new[] { $"{Sid},AAPL,{Row("20261210", "20261209", "John Roe")}" },
                Read(_output, Path.Combine("universe", "20261211.csv")));
        }

        [Test]
        public void SecondRunOnADayAddsToTheFileTheFirstDelivered()
        {
            var first = $"{Sid},AAPL,{Row("20261210", "20261209", "Jane Doe")}";
            Deliver("aapl.csv", Line("20261211", "20261210", "20261209", "Jane Doe"));
            Deliver(Path.Combine("universe", "20261211.csv"), first);

            Process("20261211",
                Trade("2026-12-09", "2026-12-10", "2026-12-10", "Jane Doe"),
                Trade("2026-12-10", "2026-12-11", "2026-12-11", "John Roe"));

            CollectionAssert.AreEquivalent(new[] { first, $"{Sid},AAPL,{Row("20261211", "20261210", "John Roe")}" },
                Read(_output, Path.Combine("universe", "20261211.csv")));
        }

        [Test]
        public void DailyRunWritesNothingWhenEveryTradeIsDelivered()
        {
            Deliver("aapl.csv", Line("20261209", "20261208", "20261205", "Jane Doe"));
            Deliver(Path.Combine("universe", "20261209.csv"), $"{Sid},AAPL,{Row("20261208", "20261205", "Jane Doe")}");

            Process("20261211", Trade("2026-12-05", "2026-12-10", "2026-12-10", "Jane Doe"));

            Assert.IsFalse(File.Exists(Path.Combine(_output, "aapl.csv")));
            CollectionAssert.IsEmpty(UniverseFiles(_output));
        }

        private void Process(string today, params string[] trades)
        {
            using var downloader = new QuiverCongressDataDownloader(Path.Combine(_root, "output"), Path.Combine(_root, "processed"), "token");
            Assert.IsTrue(downloader.Process($"[{string.Join(",", trades)}]",
                DateTime.ParseExact(today, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)));
        }

        private void Deliver(string name, params string[] lines)
        {
            var path = Path.Combine(_processed, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllLines(path, lines);
        }

        private static string[] Read(string folder, string name) => File.ReadAllLines(Path.Combine(folder, name));

        private static string[] UniverseFiles(string folder)
        {
            var universe = Path.Combine(folder, "universe");
            return Directory.Exists(universe)
                ? Directory.GetFiles(universe).Select(Path.GetFileName).OrderBy(x => x).ToArray()
                : [];
        }

        private static string Trade(string filed, string uploaded, string modified, string name) => $$"""
            {"Ticker": "AAPL", "TickerType": "ST", "Traded": "2026-10-30", "Transaction": "Purchase",
             "Trade_Size_USD": "$1,001 - $15,000", "Name": "{{name}}", "Filed": "{{filed}}", "Party": "Democratic",
             "District": "5.0", "Chamber": "House", "Quiver_Upload_Time": "{{uploaded}}", "State": "Texas",
             "last_modified": "{{modified}}"}
            """;

        private static string Row(string recorded, string filed, string name) =>
            $"{recorded},{filed},20261030,{name},Buy,1001,15000,Representatives,Democratic,5.0,Texas";

        private static string Line(string date, string recorded, string filed, string name) => $"{date},{Row(recorded, filed, name)}";

        // CI checks Lean out next to this repository
        private static string FindLeanMarketHours()
        {
            for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            {
                var path = Path.Combine(folder.FullName, "Lean", "Data", "market-hours", "market-hours-database.json");
                if (File.Exists(path))
                {
                    return path;
                }
            }
            return null;
        }
    }
}
