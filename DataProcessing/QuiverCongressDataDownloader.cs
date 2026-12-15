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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using QuantConnect.Data.Auxiliary;
using QuantConnect.DataSource;
using QuantConnect.Lean.Engine.DataFeeds;
using QuantConnect.Logging;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Util;

namespace QuantConnect.DataProcessing
{
    /// <summary>
    /// QuiverCongressDataDownloader implementation. https://www.quiverquant.com/
    /// </summary>
    public class QuiverCongressDataDownloader : QuiverDataDownloader
    {
        public const string VendorDataName = "congresstrading";

        private readonly string _destinationFolder;
        private readonly string _universeFolder;

        private readonly string _processedFolder;

        private const int LookbackDays = 7;

        // Days Quiver re-uploaded its whole House history
        private static readonly HashSet<DateTime> BulkUploadDays = [new(2023, 11, 16), new(2025, 5, 20)];

        /// <summary>
        /// Creates a new instance of <see cref="QuiverCongress"/>
        /// </summary>
        /// <param name="destinationFolder">The folder where the data will be saved</param>
        /// <param name="processedDataDirectory">The folder with the data already delivered</param>
        /// <param name="apiKey">The QuiverQuant API key</param>
        public QuiverCongressDataDownloader(string destinationFolder, string processedDataDirectory, string apiKey = null)
            : base(100, TimeSpan.FromSeconds(60), apiKey)
        {
            _processedFolder = Path.Combine(processedDataDirectory, VendorName, VendorDataName);
            _destinationFolder = Directory.CreateDirectory(Path.Combine(destinationFolder, VendorName, VendorDataName)).FullName;
            _universeFolder = Directory.CreateDirectory(Path.Combine(_destinationFolder, "universe")).FullName;
        }

        /// <summary>
        /// Runs the instance of the object.
        /// </summary>
        /// <returns>True if process all downloads successfully</returns>
        public bool Run()
        {
            Log.Trace($"QuiverCongressDataDownloader.Run(): Start downloading/processing QuiverQuant Congress data");
            var rawCongressData = HttpRequester($"bulk/congresstrading?version=v2").SynchronouslyAwaitTaskResult();
            if (string.IsNullOrWhiteSpace(rawCongressData))
            {
                Log.Trace($@"QuiverCongressDataDownloader.Run(): Received no data - {rawCongressData}");
                return false;
            }
            Log.Trace($@"QuiverCongressDataDownloader.Run(): Received data");
            return Process(rawCongressData, DateTime.UtcNow.Date);
        }

        /// <summary>
        /// Writes the trades of Quiver's bulk congress trading response that are not delivered yet
        /// </summary>
        /// <param name="rawCongressData">The response of bulk/congresstrading</param>
        /// <param name="today">The UTC date of the run</param>
        /// <returns>True if the files were written</returns>
        public bool Process(string rawCongressData, DateTime today)
        {
            var coverage = 0;
            var startDate = DateTime.MinValue;
            var stopwatch = Stopwatch.StartNew();

            try
            {
                var trades = JsonConvert
                    .DeserializeObject<List<RawQuiverCongressDataPoint>>(rawCongressData, _jsonSerializerSettings)!
                    .Where(x =>
                        // We don't have enough information to disambiguate whether this transaction,
                        // known as an "Exchange", is the acquisition or dumping of an asset.
                        x.Transaction != OrderDirection.Hold &&
                        // Stock are represented by null/empty TickerType or "Stock" or "ST" values
                        (string.IsNullOrWhiteSpace(x.TickerType) || x.TickerType is "Stock" or "ST") &&
                        x.ReportDate != null && x.ReportDate <= today);

                var delivered = ReadDeliveredRows();
                var lastDate = LastDeliveredDate();

                // The first build dates a trade when it was both public and in Quiver: the later of the NYSE trading
                // day after its filing and its upload. Quiver re-modified every House trade on its bulk days, resetting
                // their upload times, so those trades are dated by the filing alone. After that a run adds the trades it finds undelivered and dates them with its own day.
                // A delivered row never moves and none lands in a past file.
                if (lastDate != null && (delivered.Values.Any(rows => rows.Values.Any(x => x.StartsWith($"{today:yyyyMMdd},"))) ||
                    UniverseDate(today) == today && File.Exists(Path.Combine(_processedFolder, "universe", $"{today:yyyyMMdd}.csv"))))
                {
                    // Live drops rows added to a file it read: the next day's run adds them with its own day
                    Log.Trace($"QuiverCongressDataDownloader.Run(): {today:yyyyMMdd} is delivered, nothing to add");
                    return true;
                }
                var dated = lastDate == null
                    ? trades.Select(x =>
                    {
                        // RecordDate is read as the upload date
                        var filedDay = ExchangeHours.GetNextTradingDay(x.ReportDate.Value.Date);
                        x.UploadDate = x.UploadDate is { } uploaded && !BulkUploadDays.Contains(uploaded.Date) && uploaded.Date > filedDay
                            ? uploaded.Date
                            : filedDay;
                        return (Date: x.UploadDate.Value, Trade: x);
                    }).Where(x => x.Date < today)
                    // A week back from the last delivered day, so trades uploaded after a run or during a failed one are
                    // added; delivered ones are skipped below
                    : trades.Where(x => x.UploadDate >= lastDate.Value.AddDays(-LookbackDays)).Select(x => (Date: today, Trade: x));

                var congressTradesByDate = dated
                    .Where(x => !delivered.TryGetValue(Normalize(x.Trade.Ticker), out var rows) || !rows.ContainsKey(Identity(x.Trade.ToString())))
                    .GroupBy(x => x.Date, x => x.Trade)
                    .OrderBy(x => x.Key)
                    .ToDictionary(kvp => kvp.Key, kvp =>
                    {
                        // A Congressperson can make the same trade more than once per day
                        // To avoid confusion, we will group the same trades and sum their amount
                        var values = kvp.ToList();
                        var duplicates = kvp.GroupBy(x => $"{x.Ticker},{x}").Where(x => x.Count() > 1);
                        foreach (var duplicate in duplicates)
                        {
                            var trade = duplicate.FirstOrDefault();
                            values.RemoveAll(x => duplicate.Key == $"{x.Ticker},{x}");
                            values.Add(trade);
                        }
                        return values;
                    });
                Log.Trace($"QuiverCongressDataDownloader.Run(): {(lastDate == null ? "First build" : $"Adding trades uploaded since {lastDate.Value.AddDays(-LookbackDays):yyyyMMdd} on {today:yyyyMMdd}")}: {congressTradesByDate.Sum(x => x.Value.Count)} trades");

                var mapFileProvider = new LocalZipMapFileProvider();
                mapFileProvider.Initialize(new DefaultDataProvider());

                var invalidTickers = new HashSet<string>();
                var congressTradesByTicker = new Dictionary<string, List<string>>();
                var universeRowsByDate = new Dictionary<DateTime, List<string>>();

                foreach (var kvp in congressTradesByDate)
                {
                    var processDate = kvp.Key;

                    foreach (var congressTrade in kvp.Value)
                    {
                        var ticker = Normalize(congressTrade.Ticker);

                        var curRow = congressTrade.ToString();
                        SecurityIdentifier sid = null;
                        if (_canCreateUniverseFiles)
                        {
                            sid = SecurityIdentifier.GenerateEquity(ticker, Market.USA, true, mapFileProvider, processDate);
                            // Only the row is left out: the ticker's other rows stay delivered, so later runs skip them
                            if (sid.Date.Year < 1998)
                            {
                                invalidTickers.Add($"{ticker} {processDate:yyyyMMdd}");
                                continue;
                            }
                        }

                        if (!congressTradesByTicker.TryGetValue(ticker, out var tickerRows))
                        {
                            congressTradesByTicker[ticker] = tickerRows = delivered.TryGetValue(ticker, out var rows) ? [.. rows.Values] : [];
                        }
                        tickerRows.Add($"{processDate:yyyyMMdd},{curRow}");

                        if (sid != null)
                        {
                            var universeDate = UniverseDate(processDate);
                            if (!universeRowsByDate.TryGetValue(universeDate, out var universeRows))
                            {
                                // A weekend run adds to the Sunday file an earlier run delivered; live has not read it yet
                                var path = Path.Combine(_processedFolder, "universe", $"{universeDate:yyyyMMdd}.csv");
                                universeRowsByDate[universeDate] = universeRows = File.Exists(path) ? [.. File.ReadAllLines(path).Where(x => !string.IsNullOrWhiteSpace(x))] : [];
                            }
                            universeRows.Add($"{sid},{ticker},{curRow}");
                        }
                    }
                }
                universeRowsByDate.DoForEach(kvp => SaveContentToFile(_universeFolder, $"{kvp.Key:yyyyMMdd}", kvp.Value));

                if (invalidTickers.Any())
                {
                    Log.Trace($"QuiverCongressDataDownloader.Run(): Unmapped tickers on their dates: {Environment.NewLine}{string.Join(", ", invalidTickers.OrderBy(x => x))}");
                }

                startDate = congressTradesByDate.Keys.FirstOrDefault();
                coverage = congressTradesByTicker.Count;
                congressTradesByTicker.DoForEach(kvp => SaveContentToFile(_destinationFolder, kvp.Key, kvp.Value));
            }
            catch (Exception e) when (e is not UnauthorizedAccessException)
            {
                Log.Error(e);
                return false;
            }

            Log.Trace($"QuiverCongressDataDownloader.Run(): Coverage: {coverage} securities. Start Date: {startDate:yyyyMMdd}");
            Log.Trace($"QuiverCongressDataDownloader.Run(): Finished in {stopwatch.Elapsed.ToStringInvariant(null)}");
            return true;
        }

        private static string Normalize(string ticker) => ticker.Trim().ToUpperInvariant()
            .Replace("- DEFUNCT", string.Empty)
            .Replace("-DEFUNCT", string.Empty)
            .Replace(" ", string.Empty)
            .Replace("|", string.Empty)
            .Replace("/", ".")
            .Replace("-", ".");

        /// <summary>
        /// What identifies a trade in its row: filing, trade date, member, direction and amount. Quiver resets the
        /// upload date and may reformat other columns when it re-uploads a trade
        /// </summary>
        /// <summary>
        /// The universe file of a day's trades. A file is selected at the end of its day, and a universe selected on
        /// Saturday or Sunday is replaced by Monday's before the open, so Friday's and Saturday's trades go in Sunday's.
        /// </summary>
        private static DateTime UniverseDate(DateTime date) => date.DayOfWeek switch
        {
            DayOfWeek.Friday => date.AddDays(2),
            DayOfWeek.Saturday => date.AddDays(1),
            _ => date
        };

        private static string Identity(string row) => string.Join(",", row.Split(',').Skip(1).Take(6));

        private static readonly Lazy<SecurityExchangeHours> _exchangeHours =
            new(() => MarketHoursDatabase.FromDataFolder().GetExchangeHours(Market.USA, null, SecurityType.Equity));

        private static SecurityExchangeHours ExchangeHours => _exchangeHours.Value;

        /// <summary>
        /// The delivered rows of every ticker file, keyed by the trade's identity
        /// </summary>
        private Dictionary<string, Dictionary<string, string>> ReadDeliveredRows()
        {
            var delivered = new Dictionary<string, Dictionary<string, string>>();
            if (!Directory.Exists(_processedFolder))
            {
                return delivered;
            }
            foreach (var file in Directory.EnumerateFiles(_processedFolder, "*.csv"))
            {
                var rows = new Dictionary<string, string>();
                foreach (var line in File.ReadAllLines(file).Where(x => !string.IsNullOrWhiteSpace(x)))
                {
                    // The ticker file row is the date it was delivered on, then the trade's row
                    rows.TryAdd(Identity(line[(line.IndexOf(',') + 1)..]), line);
                }
                delivered[Path.GetFileNameWithoutExtension(file).ToUpperInvariant()] = rows;
            }
            return delivered;
        }

        private DateTime? LastDeliveredDate()
        {
            var universe = Path.Combine(_processedFolder, "universe");
            if (!Directory.Exists(universe))
            {
                return null;
            }
            var dates = Directory.EnumerateFiles(universe, "*.csv")
                .Select(x => DateTime.TryParseExact(Path.GetFileNameWithoutExtension(x), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : (DateTime?)null)
                .Where(x => x != null)
                .ToList();
            return dates.Count == 0 ? null : dates.Max();
        }

        /// <summary>
        /// Saves contents to disk, deleting existing zip files
        /// </summary>
        /// <param name="destinationFolder">Final destination of the data</param>
        /// <param name="name">File name</param>
        /// <param name="contents">Contents to write</param>
        private static void SaveContentToFile(string destinationFolder, string name, IEnumerable<string> contents)
        {
            static DateTime CustomParseExact(string line) => DateTime.ParseExact(line.Split(',').First(),
                "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

            var lines = new HashSet<string>(contents);

            var finalLines = (destinationFolder.Contains("universe") ?
                lines.OrderBy(x => x.Split(',').First()) :
                lines.OrderBy(CustomParseExact)).ToList();

            var finalPath = Path.Combine(destinationFolder, $"{name.ToLowerInvariant()}.csv");
            File.WriteAllLines(finalPath, finalLines);
        }

        private class RawQuiverCongressDataPoint : QuiverCongressDataPoint
        {
            /// <summary>
            /// The ticker/symbol for the company
            /// </summary>
            [JsonProperty(PropertyName = "Ticker")]
            public string Ticker { get; set; }

            /// <summary>
            /// The security type
            /// </summary>
            [JsonProperty(PropertyName = "TickerType")]
            public string TickerType { get; set; }

            /// <summary>
            /// The trade size range
            /// </summary>
            [JsonProperty(PropertyName = "Trade_Size_USD")]
            public string TradeSizeRange { get; set; }

            /// <summary>
            /// The date this data was upload to QuiverQuant's database
            /// </summary>
            [JsonProperty(PropertyName = "Quiver_Upload_Time")]
            [JsonConverter(typeof(DateTimeJsonConverter), "yyyy-MM-dd")]
            public DateTime? UploadDate { get; set; }

            /// <summary>
            /// The date this data was last modified on QuiverQuant's database
            /// </summary>
            [JsonProperty(PropertyName = "last_modified")]
            [JsonConverter(typeof(DateTimeJsonConverter), "yyyy-MM-dd")]
            public DateTime? LastModified { get; set; }

            /// <summary>
            /// Formats a string with the Raw Quiver Congress information.
            /// This information does not include the amount, since we will use this
            /// representation to group the trades of the same day, person and direction 
            /// </summary>
            public override string ToString()
            {
                var (min, max) = (double.MaxValue, double.MinValue);
                var tradeSizeRange = new StringBuilder();
                void setRange()
                {
                    var size = double.Parse(tradeSizeRange.ToString());
                    min = Math.Min(min, size);
                    max = Math.Max(max, size);
                    tradeSizeRange.Clear();
                }

                foreach (var c in TradeSizeRange.AsSpan())
                {
                    if (char.IsDigit(c))
                    {
                        tradeSizeRange.Append(c);
                    }
                    else if (c == '-')
                    {
                        setRange();
                    }
                }

                setRange();

                return string.Join(",",
                        $"{UploadDate.ToStringInvariant("yyyyMMdd")}",
                        $"{ReportDate.ToStringInvariant("yyyyMMdd")}",
                        $"{TransactionDate.ToStringInvariant("yyyyMMdd")}",
                        $"{Representative.Trim().Replace(",", ";")}",
                        $"{Transaction}",
                        min == max ? $"{min}," : $"{min},{max}",
                        $"{House}",
                        $"{Party}",
                        $"{District?.Trim()}",
                        $"{State.Trim()}"
                    );
            }
        }

    }
}