using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using ManagedShell.Common.Helpers;

namespace GlassBar
{
    /// <summary>Which keys open quick search.</summary>
    public enum LauncherHotkey
    {
        Off,
        AltSpace,
        CtrlSpace,
        CtrlAltSpace,
        AltShiftSpace
    }

    public enum SearchKind
    {
        Calculator,
        App,
        Setting,
        File,
        Command
    }

    /// <summary>One line in the quick-search results.</summary>
    public sealed class SearchResult
    {
        public SearchKind Kind;
        public string Title;
        public string Subtitle;

        /// <summary>What opens it: an AppsFolder parsing name, an ms-settings: link or a file path.</summary>
        public string Target;

        /// <summary>For the calculator: the text copied to the clipboard.</summary>
        public string Value;

        /// <summary>Where the icon comes from (a shell parsing name), or null for a glyph.</summary>
        public string IconSource;

        /// <summary>A Segoe Fluent Icons glyph shown when there is no icon.</summary>
        public string Glyph;

        public Action Command;

        public double Score;

        public string UsageKey => Kind + ":" + Target;
    }

    /// <summary>
    /// The search behind the quick-search launcher: installed apps (everything in Start's "All apps", Store
    /// apps included), Windows settings pages, files from the Windows search index, a calculator and simple
    /// unit conversions.
    /// </summary>
    internal static class QuickSearch
    {
        private sealed class AppEntry
        {
            public string Name;
            public string ParsingName;
            public string Lower;
            public string Initials;
        }

        private static List<AppEntry> _apps = new List<AppEntry>();
        private static DateTime _appsLoaded = DateTime.MinValue;
        private static int _loading;

        private static readonly Dictionary<string, ImageSource> IconCache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        #region Apps

        /// <summary>Reads the installed apps in the background (at most every few minutes) so searches are instant.</summary>
        public static Task RefreshApps(bool force = false)
        {
            if (!force && (DateTime.UtcNow - _appsLoaded).TotalMinutes < 5)
            {
                return Task.CompletedTask;
            }

            if (Interlocked.Exchange(ref _loading, 1) == 1)
            {
                return Task.CompletedTask;
            }

            // Shell COM objects want an STA thread.
            return Task.Factory.StartNew(() =>
            {
                try
                {
                    List<AppEntry> apps = LoadApps();
                    if (apps.Count > 0)
                    {
                        _apps = apps;
                        _appsLoaded = DateTime.UtcNow;
                    }
                }
                catch (Exception)
                {
                    // Keep the old list.
                }
                finally
                {
                    Interlocked.Exchange(ref _loading, 0);
                }
            }, CancellationToken.None, TaskCreationOptions.None, IconHelper.IconScheduler);
        }

        private static List<AppEntry> LoadApps()
        {
            List<AppEntry> apps = new List<AppEntry>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Type shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null)
            {
                return apps;
            }

            dynamic shell = Activator.CreateInstance(shellType);
            try
            {
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                if (folder == null)
                {
                    return apps;
                }

                foreach (dynamic item in folder.Items())
                {
                    string name = item.Name as string;
                    string path = item.Path as string;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path) || IsJunk(name, path) || !seen.Add(name + "|" + path))
                    {
                        continue;
                    }

                    apps.Add(new AppEntry
                    {
                        Name = name,
                        ParsingName = path,
                        Lower = name.ToLowerInvariant(),
                        Initials = Initials(name)
                    });
                }
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            }

            return apps;
        }

        /// <summary>Uninstallers, readme files and web links that Start lists but nobody searches for.</summary>
        private static bool IsJunk(string name, string path)
        {
            string lower = name.ToLowerInvariant();
            if (lower.StartsWith("uninstall") || lower.Contains(" uninstall") || lower.EndsWith(" readme") || lower == "readme")
            {
                return true;
            }

            return path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".url", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".chm", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
        }

        private static string Initials(string name)
        {
            return new string(name.Split(new[] { ' ', '-', '_', '.', '(', ')' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(w => char.IsLetterOrDigit(w[0]))
                .Select(w => char.ToLowerInvariant(w[0]))
                .ToArray());
        }

        /// <summary>How well a name matches: 0 is no match, higher is better.</summary>
        private static double MatchScore(string lowerName, string initials, string query)
        {
            if (lowerName == query)
            {
                return 100;
            }

            if (lowerName.StartsWith(query))
            {
                return 80 - Math.Min(20, lowerName.Length - query.Length) * 0.5;
            }

            // The start of any word: "code" finds "Visual Studio Code".
            int index = lowerName.IndexOf(query, StringComparison.Ordinal);
            while (index > 0)
            {
                if (!char.IsLetterOrDigit(lowerName[index - 1]))
                {
                    return 65 - Math.Min(20, lowerName.Length - query.Length) * 0.3;
                }

                index = lowerName.IndexOf(query, index + 1, StringComparison.Ordinal);
            }

            // Word initials: "vsc" finds "Visual Studio Code".
            if (query.Length >= 2 && initials.StartsWith(query))
            {
                return 55;
            }

            if (lowerName.Contains(query))
            {
                return 40;
            }

            return 0;
        }

        #endregion

        #region Settings pages

        private static readonly (string Name, string Uri, string Words)[] SettingsPages =
        {
            ("Display", "ms-settings:display", "screen resolution scale brightness monitor night light hdr"),
            ("Night light", "ms-settings:nightlight", "blue light warm"),
            ("Sound", "ms-settings:sound", "audio speakers headphones volume output input"),
            ("Microphone privacy", "ms-settings:privacy-microphone", "mic apps permission"),
            ("Camera privacy", "ms-settings:privacy-webcam", "webcam apps permission"),
            ("Notifications", "ms-settings:notifications", "alerts do not disturb focus"),
            ("Power & battery", "ms-settings:powersleep", "sleep battery energy saver power mode"),
            ("Storage", "ms-settings:storagesense", "disk space cleanup drive"),
            ("Multitasking", "ms-settings:multitasking", "snap windows alt tab desktops"),
            ("Clipboard", "ms-settings:clipboard", "history copy paste"),
            ("Bluetooth & devices", "ms-settings:bluetooth", "pair headphones mouse keyboard controller"),
            ("Printers & scanners", "ms-settings:printers", "printer scanner"),
            ("Mouse", "ms-settings:mousetouchpad", "pointer speed scroll"),
            ("Touchpad", "ms-settings:devices-touchpad", "gestures trackpad"),
            ("Wi-Fi", "ms-settings:network-wifi", "wireless network internet"),
            ("Network & internet", "ms-settings:network-status", "ethernet internet ip dns proxy vpn"),
            ("VPN", "ms-settings:network-vpn", "private network"),
            ("Personalization", "ms-settings:personalization", "theme colors look"),
            ("Background", "ms-settings:personalization-background", "wallpaper desktop picture"),
            ("Colors", "ms-settings:personalization-colors", "accent dark mode light mode theme"),
            ("Themes", "ms-settings:themes", "theme cursor"),
            ("Lock screen", "ms-settings:lockscreen", "lock picture"),
            ("Fonts", "ms-settings:fonts", "typeface"),
            ("Installed apps", "ms-settings:appsfeatures", "uninstall programs remove apps"),
            ("Default apps", "ms-settings:defaultapps", "browser open with file types"),
            ("Startup apps", "ms-settings:startupapps", "start sign in boot"),
            ("Accounts", "ms-settings:yourinfo", "user profile microsoft account"),
            ("Sign-in options", "ms-settings:signinoptions", "password pin hello fingerprint face"),
            ("Date & time", "ms-settings:dateandtime", "clock time zone"),
            ("Language & region", "ms-settings:regionlanguage", "keyboard layout format"),
            ("Typing", "ms-settings:typing", "autocorrect keyboard spell"),
            ("Gaming", "ms-settings:gaming-gamebar", "game bar xbox"),
            ("Game mode", "ms-settings:gaming-gamemode", "performance games"),
            ("Accessibility", "ms-settings:easeofaccess", "ease of access"),
            ("Text size", "ms-settings:easeofaccess-display", "bigger text accessibility"),
            ("Privacy & security", "ms-settings:privacy", "permissions"),
            ("Windows Security", "windowsdefender:", "antivirus defender virus firewall"),
            ("Windows Update", "ms-settings:windowsupdate", "updates patch upgrade"),
            ("Recovery", "ms-settings:recovery", "reset restore"),
            ("About this PC", "ms-settings:about", "system info specs rename pc name device"),
            ("Activation", "ms-settings:activation", "product key license"),
            ("Graphics", "ms-settings:display-advancedgraphics", "gpu preference"),
            ("Taskbar", "ms-settings:taskbar", "windows taskbar"),
            ("Control Panel", "control", "control panel classic"),
            ("Task Manager", "taskmgr", "processes performance kill"),
            ("Device Manager", "devmgmt.msc", "drivers hardware"),
        };

        #endregion

        /// <summary>
        /// The instant results for a query (calculator, apps, settings), best first. Files come separately from
        /// <see cref="SearchFiles"/> because the index can take a moment.
        /// </summary>
        public static List<SearchResult> Search(string text, IReadOnlyDictionary<string, int> usage)
        {
            List<SearchResult> results = new List<SearchResult>();
            string query = text.Trim();
            if (query.Length == 0)
            {
                return results;
            }

            SearchResult calc = Calculate(query);
            if (calc != null)
            {
                results.Add(calc);
            }

            string lower = query.ToLowerInvariant();

            foreach (AppEntry app in _apps)
            {
                double score = MatchScore(app.Lower, app.Initials, lower);
                if (score <= 0)
                {
                    continue;
                }

                results.Add(new SearchResult
                {
                    Kind = SearchKind.App,
                    Title = app.Name,
                    Subtitle = "App",
                    Target = app.ParsingName,
                    IconSource = @"shell:AppsFolder\" + app.ParsingName,
                    Glyph = "",
                    Score = score + 6
                });
            }

            foreach ((string name, string uri, string words) in SettingsPages)
            {
                string lowerName = name.ToLowerInvariant();
                double score = MatchScore(lowerName, Initials(name), lower);
                if (score <= 0 && lower.Length >= 3 && words.Split(' ').Any(w => w.StartsWith(lower)))
                {
                    score = 35;
                }

                if (score <= 0)
                {
                    continue;
                }

                results.Add(new SearchResult
                {
                    Kind = SearchKind.Setting,
                    Title = name,
                    Subtitle = "Settings",
                    Target = uri,
                    Glyph = "",
                    Score = score
                });
            }

            if (MatchScore("glassbar settings", "gs", lower) > 0 || "preferences".StartsWith(lower) && lower.Length >= 3)
            {
                results.Add(new SearchResult
                {
                    Kind = SearchKind.Command,
                    Title = "GlassBar settings",
                    Subtitle = "GlassBar",
                    Target = "glassbar:settings",
                    Glyph = "",
                    Command = () => (System.Windows.Application.Current as App)?.ShowSettings(),
                    Score = MatchScore("glassbar settings", "gs", lower)
                });
            }

            // Things opened often from here rank higher.
            foreach (SearchResult result in results)
            {
                if (result.Kind != SearchKind.Calculator && usage != null && usage.TryGetValue(result.UsageKey, out int count))
                {
                    result.Score += Math.Min(30, 8 * Math.Log(1 + count, 2));
                }
            }

            return results
                .OrderByDescending(r => r.Kind == SearchKind.Calculator)
                .ThenByDescending(r => r.Score)
                .ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)
                .Take(8)
                .ToList();
        }

        #region Files

        /// <summary>Files and folders whose name matches, from the Windows search index (what Start's search uses).</summary>
        public static List<SearchResult> SearchFiles(string text, int max, CancellationToken cancel)
        {
            List<SearchResult> results = new List<SearchResult>();
            string query = text.Trim();
            if (query.Length < 2 || cancel.IsCancellationRequested)
            {
                return results;
            }

            // Words are matched as name prefixes. Quotes and wildcards are removed so they can't break the query.
            string[] words = Regex.Replace(query, "[\"'*%_\\[\\]]", " ")
                .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                return results;
            }

            string contains = string.Join(" AND ", words.Select(w => "\"" + w + "*\""));
            string sql = "SELECT TOP " + (max * 3) + " System.ItemPathDisplay, System.ItemNameDisplay, System.ItemType " +
                         "FROM SystemIndex WHERE SCOPE='file:' " +
                         "AND CONTAINS(System.FileName, '" + contains.Replace("'", "''") + "') " +
                         "ORDER BY System.DateModified DESC";

            try
            {
                using (OleDbConnection connection = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';"))
                {
                    connection.Open();
                    using (OleDbCommand command = new OleDbCommand(sql, connection))
                    using (OleDbDataReader reader = command.ExecuteReader())
                    {
                        while (reader != null && reader.Read() && results.Count < max && !cancel.IsCancellationRequested)
                        {
                            string path = reader.IsDBNull(0) ? null : reader.GetString(0);
                            string name = reader.IsDBNull(1) ? null : reader.GetString(1);
                            if (string.IsNullOrEmpty(path) || IsNoise(path))
                            {
                                continue;
                            }

                            string type = reader.IsDBNull(2) ? "" : reader.GetValue(2)?.ToString() ?? "";
                            bool folder = type.Equals("Directory", StringComparison.OrdinalIgnoreCase);
                            results.Add(new SearchResult
                            {
                                Kind = SearchKind.File,
                                Title = name ?? System.IO.Path.GetFileName(path),
                                Subtitle = ShortenPath(System.IO.Path.GetDirectoryName(path) ?? path),
                                Target = path,
                                IconSource = path,
                                Glyph = folder ? "" : "",
                                Score = 20
                            });
                        }
                    }
                }
            }
            catch (Exception)
            {
                // The search service is off or the index is busy: no file results.
            }

            return results;
        }

        /// <summary>App data, caches and other files nobody looks for by name.</summary>
        private static bool IsNoise(string path)
        {
            string lower = path.ToLowerInvariant();
            return lower.Contains(@"\appdata\") || lower.Contains(@"\node_modules\") || lower.Contains(@"\.git\") ||
                   lower.Contains(@"\$recycle.bin\") || lower.Contains(@"\windows\") || lower.Contains(@"\obj\") ||
                   lower.Contains(@"\bin\debug\") || lower.Contains(@"\bin\release\");
        }

        private static string ShortenPath(string folder)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home) && folder.StartsWith(home, StringComparison.OrdinalIgnoreCase))
            {
                folder = "~" + folder.Substring(home.Length);
            }

            return folder;
        }

        #endregion

        #region Opening

        public static void Open(SearchResult result, bool showInFolder = false)
        {
            try
            {
                switch (result.Kind)
                {
                    case SearchKind.Calculator:
                        System.Windows.Clipboard.SetText(result.Value ?? result.Title);
                        break;
                    case SearchKind.App:
                        Process.Start(new ProcessStartInfo("explorer.exe", "\"shell:AppsFolder\\" + result.Target + "\"") { UseShellExecute = true });
                        break;
                    case SearchKind.Setting:
                        Process.Start(new ProcessStartInfo(result.Target) { UseShellExecute = true });
                        break;
                    case SearchKind.File:
                        if (showInFolder)
                        {
                            Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + result.Target + "\"") { UseShellExecute = true });
                        }
                        else
                        {
                            Process.Start(new ProcessStartInfo(result.Target) { UseShellExecute = true });
                        }

                        break;
                    case SearchKind.Command:
                        result.Command?.Invoke();
                        break;
                }
            }
            catch (Exception ex)
            {
                App.LogError("Quick search could not open " + result.Target, ex);
            }
        }

        /// <summary>The icon for a result, loaded on the shell's icon thread and cached.</summary>
        public static Task<ImageSource> LoadIcon(SearchResult result, int size)
        {
            string source = result.IconSource;
            if (string.IsNullOrEmpty(source))
            {
                return Task.FromResult<ImageSource>(null);
            }

            lock (IconCache)
            {
                if (IconCache.TryGetValue(source, out ImageSource cached))
                {
                    return Task.FromResult(cached);
                }
            }

            return Task.Factory.StartNew(() =>
            {
                ImageSource icon = ShellIcons.Load(source, size);
                lock (IconCache)
                {
                    if (IconCache.Count > 400)
                    {
                        IconCache.Clear();
                    }

                    IconCache[source] = icon;
                }

                return icon;
            }, CancellationToken.None, TaskCreationOptions.None, IconHelper.IconScheduler);
        }

        #endregion

        #region Calculator and units

        private static SearchResult Calculate(string query)
        {
            SearchResult units = ConvertUnits(query);
            if (units != null)
            {
                return units;
            }

            // Only things that look like sums: digits plus at least one operator or function.
            string expression = query.TrimStart('=').Trim();
            if (!Regex.IsMatch(expression, @"\d") ||
                !Regex.IsMatch(expression, @"^[\d\s\.\,\+\-\*/x×÷\^%\(\)a-z]+$", RegexOptions.IgnoreCase) ||
                !Regex.IsMatch(expression, @"[\+\-\*/x×÷\^%\(]|sqrt|pi", RegexOptions.IgnoreCase))
            {
                return null;
            }

            try
            {
                double value = new Calculator(expression).Evaluate();
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    return null;
                }

                string shown = FormatNumber(value);
                return new SearchResult
                {
                    Kind = SearchKind.Calculator,
                    Title = "= " + shown,
                    Subtitle = expression + "   ·   Enter copies the answer",
                    Value = shown.Replace(",", ""),
                    Target = "calc",
                    Glyph = "",
                    Score = 1000
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string FormatNumber(double value)
        {
            if (Math.Abs(value) >= 1e15 || (Math.Abs(value) < 1e-6 && value != 0))
            {
                return value.ToString("G10", CultureInfo.InvariantCulture);
            }

            double rounded = Math.Round(value, 10);
            return rounded == Math.Floor(rounded)
                ? rounded.ToString("#,0", CultureInfo.InvariantCulture)
                : rounded.ToString("#,0.##########", CultureInfo.InvariantCulture);
        }

        private sealed class Unit
        {
            public string Group;
            public string Name;
            public double Factor; // to the group's base unit
        }

        private static readonly Dictionary<string, Unit> Units = BuildUnits();

        private static Dictionary<string, Unit> BuildUnits()
        {
            Dictionary<string, Unit> units = new Dictionary<string, Unit>(StringComparer.OrdinalIgnoreCase);
            void Add(string group, string name, double factor, params string[] aliases)
            {
                Unit unit = new Unit { Group = group, Name = name, Factor = factor };
                foreach (string alias in aliases)
                {
                    units[alias] = unit;
                }
            }

            // Length (metres)
            Add("length", "mm", 0.001, "mm", "millimeter", "millimeters", "millimetre", "millimetres");
            Add("length", "cm", 0.01, "cm", "centimeter", "centimeters", "centimetre", "centimetres");
            Add("length", "m", 1, "m", "meter", "meters", "metre", "metres");
            Add("length", "km", 1000, "km", "kilometer", "kilometers", "kilometre", "kilometres");
            Add("length", "in", 0.0254, "in", "inch", "inches", "\"");
            Add("length", "ft", 0.3048, "ft", "foot", "feet", "'");
            Add("length", "yd", 0.9144, "yd", "yard", "yards");
            Add("length", "mi", 1609.344, "mi", "mile", "miles");
            // Weight (kilograms)
            Add("weight", "g", 0.001, "g", "gram", "grams");
            Add("weight", "kg", 1, "kg", "kilo", "kilos", "kilogram", "kilograms");
            Add("weight", "oz", 0.028349523125, "oz", "ounce", "ounces");
            Add("weight", "lb", 0.45359237, "lb", "lbs", "pound", "pounds");
            Add("weight", "st", 6.35029318, "st", "stone", "stones");
            // Volume (litres)
            Add("volume", "ml", 0.001, "ml", "milliliter", "milliliters", "millilitre", "millilitres");
            Add("volume", "l", 1, "l", "liter", "liters", "litre", "litres");
            Add("volume", "gal", 3.785411784, "gal", "gallon", "gallons");
            Add("volume", "cup", 0.2365882365, "cup", "cups");
            Add("volume", "fl oz", 0.0295735295625, "floz", "fl oz", "fluid ounce", "fluid ounces");
            // Speed (metres per second)
            Add("speed", "km/h", 1 / 3.6, "km/h", "kmh", "kph");
            Add("speed", "mph", 0.44704, "mph");
            Add("speed", "m/s", 1, "m/s");
            // Data (bytes, 1024-based as Windows shows sizes)
            Add("data", "B", 1, "b", "byte", "bytes");
            Add("data", "KB", 1024, "kb", "kilobyte", "kilobytes");
            Add("data", "MB", 1024d * 1024, "mb", "megabyte", "megabytes");
            Add("data", "GB", 1024d * 1024 * 1024, "gb", "gigabyte", "gigabytes");
            Add("data", "TB", 1024d * 1024 * 1024 * 1024, "tb", "terabyte", "terabytes");
            // Temperature (handled separately)
            Add("temperature", "°C", 0, "c", "°c", "celsius", "centigrade");
            Add("temperature", "°F", 0, "f", "°f", "fahrenheit");
            Add("temperature", "K", 0, "k", "kelvin");
            return units;
        }

        /// <summary>"5 km to mi", "72 f in c", "3.5 lb kg".</summary>
        private static SearchResult ConvertUnits(string query)
        {
            Match match = Regex.Match(query.Trim(),
                @"^(-?[\d\.,]+)\s*([a-z°/""' ]+?)\s+(?:to|in|as|=|into)?\s*([a-z°/""' ]+)$", RegexOptions.IgnoreCase);
            if (!match.Success ||
                !double.TryParse(match.Groups[1].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double amount) ||
                !Units.TryGetValue(match.Groups[2].Value.Trim(), out Unit from) ||
                !Units.TryGetValue(match.Groups[3].Value.Trim(), out Unit to) ||
                from.Group != to.Group || from == to)
            {
                return null;
            }

            double result;
            if (from.Group == "temperature")
            {
                double kelvin = from.Name == "°C" ? amount + 273.15 : from.Name == "°F" ? (amount - 32) * 5 / 9 + 273.15 : amount;
                result = to.Name == "°C" ? kelvin - 273.15 : to.Name == "°F" ? (kelvin - 273.15) * 9 / 5 + 32 : kelvin;
            }
            else
            {
                result = amount * from.Factor / to.Factor;
            }

            string shown = FormatNumber(Math.Round(result, Math.Abs(result) < 1 ? 6 : 4));
            return new SearchResult
            {
                Kind = SearchKind.Calculator,
                Title = "= " + shown + " " + to.Name,
                Subtitle = FormatNumber(amount) + " " + from.Name + "   ·   Enter copies the answer",
                Value = shown.Replace(",", ""),
                Target = "units",
                Glyph = "",
                Score = 1000
            };
        }

        /// <summary>A small calculator: + - * / ^ %, brackets, sqrt, pi. "x" and "×" also multiply.</summary>
        private sealed class Calculator
        {
            private readonly string _text;
            private int _pos;

            public Calculator(string text)
            {
                _text = text.ToLowerInvariant().Replace(",", "").Replace("×", "*").Replace("÷", "/").Replace(" ", "");
            }

            public double Evaluate()
            {
                double value = Sum();
                if (_pos != _text.Length)
                {
                    throw new FormatException();
                }

                return value;
            }

            private char Peek => _pos < _text.Length ? _text[_pos] : '\0';

            private double Sum()
            {
                double value = Product();
                while (Peek == '+' || Peek == '-')
                {
                    char op = _text[_pos++];
                    double right = Product();
                    value = op == '+' ? value + right : value - right;
                }

                return value;
            }

            private double Product()
            {
                double value = Power();
                while (true)
                {
                    char op = Peek;
                    if (op == '*' || op == '/' || op == 'x')
                    {
                        _pos++;
                        double right = Power();
                        value = op == '/' ? value / right : value * right;
                    }
                    else if (op == '(' || char.IsDigit(op) || op == 'p' || op == 's')
                    {
                        value *= Power(); // implied multiplication: 2(3+4), 2pi
                    }
                    else
                    {
                        return value;
                    }
                }
            }

            private double Power()
            {
                double value = Unary();
                if (Peek == '^')
                {
                    _pos++;
                    value = Math.Pow(value, Power()); // right-associative
                }

                return value;
            }

            private double Unary()
            {
                if (Peek == '-')
                {
                    _pos++;
                    return -Unary();
                }

                if (Peek == '+')
                {
                    _pos++;
                    return Unary();
                }

                double value = Atom();
                while (Peek == '%')
                {
                    _pos++;
                    value /= 100;
                }

                return value;
            }

            private double Atom()
            {
                if (Peek == '(')
                {
                    _pos++;
                    double inner = Sum();
                    if (Peek != ')')
                    {
                        throw new FormatException();
                    }

                    _pos++;
                    return inner;
                }

                if (_text.Substring(_pos).StartsWith("sqrt"))
                {
                    _pos += 4;
                    return Math.Sqrt(Unary());
                }

                if (_text.Substring(_pos).StartsWith("pi"))
                {
                    _pos += 2;
                    return Math.PI;
                }

                int start = _pos;
                while (char.IsDigit(Peek) || Peek == '.')
                {
                    _pos++;
                }

                if (start == _pos)
                {
                    throw new FormatException();
                }

                return double.Parse(_text.Substring(start, _pos - start), CultureInfo.InvariantCulture);
            }
        }

        #endregion
    }
}
