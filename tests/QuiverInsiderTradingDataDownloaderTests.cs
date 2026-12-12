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
using System.IO;
using System.IO.Compression;
using System.Linq;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using QuantConnect.Configuration;
using QuantConnect.DataProcessing;
using QuantConnect.DataSource;

namespace QuantConnect.DataLibrary.Tests
{
    [TestFixture]
    public class QuiverInsiderTradingDataDownloaderTests
    {
        private const string Row = "P,150.25,100,500,A,D,John Smith,CEO,T,T,F,F";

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
                $"20261210,,20261209,{Row}",
                $"20261210,,20261208,{Row}",
                $"20261211,,20261210,{Row}",
                $"20261212,,20261211,{Row}");

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 12)));

            CollectionAssert.AreEquivalent(new[] { "20261212.csv" }, Directory.GetFiles(_outputUniverse).Select(Path.GetFileName));
            CollectionAssert.AreEqual(new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261210,{Row},20261211",
                $"AAPL R735QTJ8XC9X,AAPL,,20261211,{Row},20261212"
            }, File.ReadAllLines(Path.Combine(_outputUniverse, "20261212.csv")));
        }

        [Test]
        public void SecondRunOnTheSameDayKeepsTheRowsTheFirstPublished()
        {
            File.WriteAllLines(Path.Combine(_processedUniverse, "20261212.csv"), new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261210,{Row},20261211"
            });

            var downloader = CreateDownloader(
                $"20261211,,20261210,{Row}",
                $"20261212,,20261211,{Row}");

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 12)));

            CollectionAssert.AreEquivalent(new[] { "20261212.csv" }, Directory.GetFiles(_outputUniverse).Select(Path.GetFileName));
            CollectionAssert.AreEqual(new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261210,{Row},20261211",
                $"AAPL R735QTJ8XC9X,AAPL,,20261211,{Row},20261212"
            }, File.ReadAllLines(Path.Combine(_outputUniverse, "20261212.csv")));
        }

        [Test]
        public void WritesNoFileWhenEveryRowIsPublished()
        {
            File.WriteAllLines(Path.Combine(_processedUniverse, "20261211.csv"), new[]
            {
                $"AAPL R735QTJ8XC9X,AAPL,,20261210,{Row},20261211"
            });

            var downloader = CreateDownloader($"20261211,,20261210,{Row}");

            Assert.IsTrue(downloader.ProcessUniverse(new DateTime(2026, 12, 12)));

            CollectionAssert.IsEmpty(Directory.GetFiles(_outputUniverse));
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

        private TestDownloader CreateDownloader(params string[] lines)
        {
            var downloader = new TestDownloader(Path.Combine(_root, "output"), Path.Combine(_root, "processed"));
            downloader.Add("AAPL", lines);
            return downloader;
        }

        private class TestDownloader : QuiverInsiderTradingDataDownloader
        {
            public TestDownloader(string destinationFolder, string processedDataDirectory)
                : base(destinationFolder, processedDataDirectory, "token")
            {
            }

            public void Add(string ticker, string[] lines)
            {
                _insiderTradingByTicker[ticker] = [.. lines];
            }
        }
    }
}
