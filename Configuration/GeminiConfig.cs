using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobHuntingAgent.Configuration
{
    public class GeminiConfig
    {
        public string ApiKey { get; set; } = string.Empty;
        public string ApiKeySource { get; set; } = string.Empty;
        public string ModelName { get; set; } = "gemini-3.8-flash";
        public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com";
        public string WorkDirectory { get; set; } = Directory.GetCurrentDirectory();

        public static GeminiConfig Resolve(string[]? args = null)
        {
            var config = new GeminiConfig();

            // 1. Check local appsettings.json (cwd, then executable directory) for WorkDirectory & Model
            string localSettings = Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json");
            if (!File.Exists(localSettings))
            {
                localSettings = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            }

            if (File.Exists(localSettings))
            {
                try
                {
                    string json = File.ReadAllText(localSettings);
                    var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                    using var doc = JsonDocument.Parse(json, opts);

                    if (doc.RootElement.TryGetProperty("WorkDirectory", out var workProp))
                    {
                        string? dir = workProp.GetString();
                        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                        {
                            config.WorkDirectory = Path.GetFullPath(dir);
                        }
                    }

                    if (doc.RootElement.TryGetProperty("Gemini", out var gemProp))
                    {
                        if (gemProp.TryGetProperty("ModelName", out var mProp))
                        {
                            string? m = mProp.GetString();
                            if (!string.IsNullOrWhiteSpace(m)) config.ModelName = m.Trim();
                        }
                        if (gemProp.TryGetProperty("ApiKey", out var kProp))
                        {
                            string? k = kProp.GetString();
                            if (!string.IsNullOrWhiteSpace(k))
                            {
                                config.ApiKey = k.Trim();
                                config.ApiKeySource = localSettings;
                            }
                        }
                    }
                }
                catch { }
            }

            // 2. Environment variable for WorkDirectory
            string? envWorkDir = Environment.GetEnvironmentVariable("JOB_WORK_DIR");
            if (!string.IsNullOrWhiteSpace(envWorkDir) && Directory.Exists(envWorkDir))
            {
                config.WorkDirectory = Path.GetFullPath(envWorkDir);
            }

            // 3. Check CLI args for --dir or -d (highest precedence)
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if ((args[i] == "--dir" || args[i] == "-d" || args[i] == "-w") && i + 1 < args.Length)
                    {
                        string dirArg = args[i + 1].Trim('\"', '\'');
                        if (Directory.Exists(dirArg))
                        {
                            config.WorkDirectory = Path.GetFullPath(dirArg);
                        }
                    }
                }
            }

            // 4. Resolve API Key if not set yet (env vars first, then FancyApp fallback)
            if (string.IsNullOrWhiteSpace(config.ApiKey))
            {
                string[] envVarNames = new[] { "GEMINI_API_KEY", "Gemini-API-Key", "GOOGLE_API_KEY" };
                EnvironmentVariableTarget[] scopes = OperatingSystem.IsWindows()
                    ? new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }
                    : new[] { EnvironmentVariableTarget.Process };

                foreach (var scope in scopes)
                {
                    foreach (var varName in envVarNames)
                    {
                        string? envKey = Environment.GetEnvironmentVariable(varName, scope);
                        if (!string.IsNullOrWhiteSpace(envKey))
                        {
                            config.ApiKey = envKey.Trim();
                            config.ApiKeySource = $"env:{varName} ({scope})";
                            return config;
                        }
                    }
                }

                // Check FancyApp
                string[] candidateFiles = new[]
                {
                    @"D:\prj\FancyApp\appsettings.json",
                    @"D:\prj\FancyApp\appsettings.Development.json",
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\..\FancyApp\appsettings.json")
                };

                foreach (var path in candidateFiles)
                {
                    if (File.Exists(path) && TryExtractApiKey(path, config))
                    {
                        config.ApiKeySource = path;
                        return config;
                    }
                }

                // Check FancyApp GeminiBookingParser.cs
                string parserPath = @"D:\prj\FancyApp\Services\GeminiBookingParser.cs";
                if (File.Exists(parserPath))
                {
                    string code = File.ReadAllText(parserPath);
                    var match = Regex.Match(code, @"ApiKey\s*=\s*""([^""]+)""");
                    if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
                    {
                        config.ApiKey = match.Groups[1].Value.Trim();
                        config.ApiKeySource = parserPath;
                        return config;
                    }
                }
            }

            return config;
        }

        private static bool TryExtractApiKey(string filePath, GeminiConfig config)
        {
            try
            {
                string json = File.ReadAllText(filePath);
                var options = new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                };

                using var doc = JsonDocument.Parse(json, options);
                if (doc.RootElement.TryGetProperty("Gemini", out var geminiProp))
                {
                    if (geminiProp.TryGetProperty("ApiKey", out var apiKeyProp))
                    {
                        string? key = apiKeyProp.GetString();
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            config.ApiKey = key.Trim();
                            if (geminiProp.TryGetProperty("ModelName", out var modelProp))
                            {
                                string? model = modelProp.GetString();
                                if (!string.IsNullOrWhiteSpace(model)) config.ModelName = model.Trim();
                            }
                            if (geminiProp.TryGetProperty("BaseUrl", out var baseProp))
                            {
                                string? bUrl = baseProp.GetString();
                                if (!string.IsNullOrWhiteSpace(bUrl)) config.BaseUrl = bUrl.Trim();
                            }
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }
    }
}
