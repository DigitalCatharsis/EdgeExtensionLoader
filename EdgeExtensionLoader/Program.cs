
using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;

internal static class Program
{
    private const string ConfigFileName = "config.json";

    private const string DeploymentFolder =
        "EdgeExtensionInstaller";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static int Main()
    {
        try
        {
            return Run();
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine($"ОШИБКА: {ex.Message}");
            return 1;
        }
    }

    private static int Run()
    {
        string configPath = Path.Combine(
            AppContext.BaseDirectory,
            ConfigFileName);

        // Создаём конфигурацию при первом запуске.
        if (!File.Exists(configPath))
        {
            CreateDefaultConfig(configPath);

            Console.WriteLine("Создан config.json.");
            Console.WriteLine("Заполните пути к расширениям и повторите запуск.");

            return 0;
        }

        AppConfig config = LoadConfig(configPath);

        if (config.Extensions.Count == 0)
            throw new InvalidOperationException(
                "В конфигурации отсутствуют расширения.");

        // Edge должен быть закрыт.
        if (IsEdgeRunning())
        {
            Console.WriteLine(
                "Закройте Microsoft Edge перед установкой.");

            return 2;
        }

        string edgePath = FindEdgeExecutable(
            config.EdgeExecutablePath);

        // Постоянный каталог распространения.
        string localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);

        string deploymentRoot = Path.Combine(
            localAppData,
            DeploymentFolder);

        Directory.CreateDirectory(deploymentRoot);

        var results = new List<BuiltExtension>();

        var names = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        Console.WriteLine("=== EDGE EXTENSION INSTALLER ===");
        Console.WriteLine();

        // Этап 1. Сборка расширений.
        foreach (ExtensionConfig extension in config.Extensions)
        {
            string sourcePath = ResolvePath(
                extension.Path,
                Path.GetDirectoryName(configPath)!);

            string extensionName = GetExtensionDirectoryName(
                sourcePath);

            if (!names.Add(extensionName))
            {
                throw new InvalidOperationException(
                    $"Повторяется имя расширения: {extensionName}");
            }

            Console.WriteLine($"Обработка: {extensionName}");

            BuiltExtension result = BuildExtension(
                sourcePath,
                extensionName,
                extension.PrivateKeyPath,
                deploymentRoot,
                edgePath,
                Path.GetDirectoryName(configPath)!);

            results.Add(result);

            Console.WriteLine($"  ID: {result.ExtensionId}");
            Console.WriteLine($"  Версия: {result.Version}");
            Console.WriteLine($"  CRX: {result.CrxPath}");
            Console.WriteLine();
        }

        // Этап 2. Проверяем возможность автоматической установки.
        if (!IsActiveDirectoryJoined())
        {
            Console.WriteLine(
                "Автоматическая установка невозможна.");

            Console.WriteLine(
                "Компьютер не присоединён к Active Directory.");

            Console.WriteLine();
            Console.WriteLine(
                "CRX-пакеты успешно подготовлены:");

            foreach (var result in results)
                Console.WriteLine(result.CrxPath);

            Console.WriteLine();
            Console.WriteLine(
                "Для автоматической установки сторонних расширений " +
                "через политику Edge требуется управляемое устройство.");

            Console.WriteLine(
                "На обычном ПК потребуется поддерживаемая ручная установка.");

            return 3;
        }

        // Этап 3. Регистрируем расширения.
        foreach (BuiltExtension result in results)
        {
            RegisterExtension(result);

            Console.WriteLine(
                $"Зарегистрировано: {result.ExtensionName}");
        }

        // Этап 4. Запускаем Edge без специальных параметров загрузки.
        // Расширения должны обнаруживаться через политику.
        if (config.OpenExtensionsPage)
        {
            StartEdge(edgePath, "edge://extensions/");
        }

        Console.WriteLine();
        Console.WriteLine("Установка зарегистрирована.");
        Console.WriteLine(
            "Расширения будут загружаться средствами Edge.");

        return 0;
    }

    // ==================================================
    // CONFIG
    // ==================================================

    private static AppConfig LoadConfig(string path)
    {
        string json = File.ReadAllText(path);

        return JsonSerializer.Deserialize<AppConfig>(
            json, JsonOptions)
            ?? throw new InvalidDataException(
                "Не удалось прочитать config.json.");
    }

    private static void CreateDefaultConfig(string path)
    {
        var config = new AppConfig
        {
            EdgeExecutablePath = "",
            OpenExtensionsPage = true,

            Extensions = new List<ExtensionConfig>
            {
                new()
                {
                    Path = @"%LOCALAPPDATA%\MyEdgeExtensions\our_extension\3.2.8_0",
                    PrivateKeyPath = ""
                }
            }
        };

        File.WriteAllText(
            path,
            JsonSerializer.Serialize(config, JsonOptions),
            new UTF8Encoding(false));
    }

    private static string ResolvePath(
        string path,
        string baseDirectory)
    {
        path = Environment.ExpandEnvironmentVariables(
            path.Trim());

        return Path.GetFullPath(
            Path.IsPathRooted(path)
                ? path
                : Path.Combine(baseDirectory, path));
    }

    // ==================================================
    // EXTENSION BUILD
    // ==================================================

    private static BuiltExtension BuildExtension(
        string sourcePath,
        string extensionName,
        string? configuredKeyPath,
        string deploymentRoot,
        string edgePath,
        string configDirectory)
    {
        if (!Directory.Exists(sourcePath))
            throw new DirectoryNotFoundException(sourcePath);

        string originalManifest = Path.Combine(
            sourcePath,
            "manifest.json");

        if (!File.Exists(originalManifest))
            throw new FileNotFoundException(
                "Не найден manifest.json.", originalManifest);

        // Проверяем оригинальный манифест.
        JsonObject manifest = ReadManifest(originalManifest);

        string version = manifest["version"]?.GetValue<string>()
            ?? throw new InvalidDataException(
                "В manifest.json отсутствует version.");

        int manifestVersion =
            manifest["manifest_version"]?.GetValue<int>()
            ?? throw new InvalidDataException(
                "Некорректный manifest_version.");

        if (manifestVersion is not (2 or 3))
            throw new InvalidDataException(
                $"Неподдерживаемая версия манифеста: {manifestVersion}");

        // Постоянный каталог конкретного расширения.
        string extensionRoot = Path.Combine(
            deploymentRoot,
            extensionName);

        Directory.CreateDirectory(extensionRoot);

        string stagedSource = Path.Combine(
            extensionRoot,
            "source");

        string crxPath = Path.Combine(
            extensionRoot,
            "source.crx");

        string updateXmlPath = Path.Combine(
            extensionRoot,
            "updates.xml");

        string keyPath = string.IsNullOrWhiteSpace(configuredKeyPath)
            ? Path.Combine(extensionRoot, "private-key.pem")
            : ResolvePath(configuredKeyPath, configDirectory);

        string? keyDirectory = Path.GetDirectoryName(keyPath);

        if (!string.IsNullOrEmpty(keyDirectory))
            Directory.CreateDirectory(keyDirectory);

        // Копируем исходники, не изменяя оригинал.
        if (Directory.Exists(stagedSource))
            Directory.Delete(stagedSource, true);

        CopyDirectory(sourcePath, stagedSource);

        // Проверяем/создаём постоянный ключ.
        EnsurePrivateKey(keyPath);

        byte[] publicKey;

        using (RSA rsa = RSA.Create())
        {
            rsa.ImportFromPem(File.ReadAllText(keyPath));

            publicKey = rsa.ExportSubjectPublicKeyInfo();
        }

        // Если оригинал содержит собственный ключ,
        // он обязан совпадать с используемым PEM.
        ValidateManifestKey(manifest, publicKey);

        string extensionId = CalculateExtensionId(publicKey);

        // Указываем локальный XML для обновления.
        string updateUrl = new Uri(updateXmlPath).AbsoluteUri;

        string stagedManifestPath = Path.Combine(
            stagedSource,
            "manifest.json");

        JsonObject stagedManifest = ReadManifest(
            stagedManifestPath);

        stagedManifest["update_url"] = updateUrl;

        File.WriteAllText(
            stagedManifestPath,
            stagedManifest.ToJsonString(JsonOptions),
            new UTF8Encoding(false));

        // Удаляем предыдущую сборку.
        if (File.Exists(crxPath))
            File.Delete(crxPath);

        // Упаковываем средствами Chromium/Edge.
        PackExtension(
            edgePath,
            stagedSource,
            crxPath,
            keyPath,
            extensionRoot);

        if (!File.Exists(crxPath) ||
            new FileInfo(crxPath).Length == 0)
        {
            throw new InvalidOperationException(
                "Edge не создал CRX-файл.");
        }

        // Создаём локальный update manifest.
        CreateUpdateXml(
            updateXmlPath,
            extensionId,
            new Uri(crxPath).AbsoluteUri,
            version);

        return new BuiltExtension
        {
            ExtensionName = extensionName,
            ExtensionId = extensionId,
            Version = version,
            SourcePath = stagedSource,
            CrxPath = crxPath,
            UpdateXmlPath = updateXmlPath,
            UpdateUrl = updateUrl
        };
    }

    // ==================================================
    // MANIFEST
    // ==================================================

    private static JsonObject ReadManifest(string path)
    {
        JsonNode? node = JsonNode.Parse(
            File.ReadAllText(path));

        return node as JsonObject
            ?? throw new InvalidDataException(
                $"Некорректный manifest.json: {path}");
    }

    private static void ValidateManifestKey(
        JsonObject manifest,
        byte[] publicKey)
    {
        if (manifest["key"] == null)
            return;

        string? key = manifest["key"]?.GetValue<string>();

        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidDataException(
                "Некорректный key в manifest.json.");

        byte[] manifestPublicKey =
            Convert.FromBase64String(key);

        if (!manifestPublicKey.SequenceEqual(publicKey))
        {
            throw new InvalidOperationException(
                "Ключ PEM не соответствует ключу в manifest.json. " +
                "Укажите исходный закрытый ключ в config.json.");
        }
    }

    // ==================================================
    // PRIVATE KEY
    // ==================================================

    private static void EnsurePrivateKey(string path)
    {
        if (File.Exists(path))
        {
            using RSA rsa = RSA.Create();
            rsa.ImportFromPem(File.ReadAllText(path));
            return;
        }

        using (RSA rsa = RSA.Create(2048))
        {
            File.WriteAllText(
                path,
                rsa.ExportPkcs8PrivateKeyPem(),
                new UTF8Encoding(false));
        }

        Console.WriteLine(
            $"Создан ключ подписи: {path}");
    }

    // ==================================================
    // EXTENSION ID
    // ==================================================

    private static string CalculateExtensionId(
        byte[] publicKey)
    {
        byte[] hash = SHA256.HashData(publicKey);

        var id = new StringBuilder(32);

        for (int i = 0; i < 16; i++)
        {
            id.Append((char)('a' + (hash[i] >> 4)));
            id.Append((char)('a' + (hash[i] & 0x0F)));
        }

        return id.ToString();
    }

    // ==================================================
    // CRX PACKING
    // ==================================================

    private static void PackExtension(
        string edgePath,
        string sourcePath,
        string crxPath,
        string keyPath,
        string workingDirectory)
    {
        string tempProfile = Path.Combine(
            Path.GetTempPath(),
            "EdgePack_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempProfile);

        try
        {
            var info = new ProcessStartInfo
            {
                FileName = edgePath,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            info.ArgumentList.Add(
                $"--pack-extension={sourcePath}");

            info.ArgumentList.Add(
                $"--pack-extension-key={keyPath}");

            // Изолированный профиль, чтобы не использовать
            // существующую пользовательскую сессию.
            info.ArgumentList.Add(
                $"--user-data-dir={tempProfile}");

            info.ArgumentList.Add("--no-first-run");

            using Process process = Process.Start(info)
                ?? throw new InvalidOperationException(
                    "Не удалось запустить упаковщик Edge.");

            Stopwatch timer = Stopwatch.StartNew();

            long previousLength = -1;
            int stableChecks = 0;

            while (timer.Elapsed < TimeSpan.FromSeconds(45))
            {
                if (File.Exists(crxPath))
                {
                    long length = new FileInfo(crxPath).Length;

                    if (length > 0 && length == previousLength)
                        stableChecks++;
                    else
                        stableChecks = 0;

                    previousLength = length;

                    if (stableChecks >= 4)
                        break;
                }

                if (process.HasExited)
                    break;

                Thread.Sleep(250);
            }

            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }

            if (!File.Exists(crxPath) ||
                new FileInfo(crxPath).Length == 0)
            {
                throw new InvalidOperationException(
                    "Не удалось упаковать расширение. " +
                    "Проверьте поддержку --pack-extension " +
                    "в установленной версии Edge.");
            }
        }
        finally
        {
            if (Directory.Exists(tempProfile))
            {
                try
                {
                    Directory.Delete(tempProfile, true);
                }
                catch
                {
                    // Временный профиль можно удалить позже.
                }
            }
        }
    }

    // ==================================================
    // UPDATE XML
    // ==================================================

    private static void CreateUpdateXml(
        string xmlPath,
        string extensionId,
        string crxUrl,
        string version)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(false)
        };

        using XmlWriter writer = XmlWriter.Create(
            xmlPath,
            settings);

        writer.WriteStartDocument();

        writer.WriteStartElement(
            "gupdate",
            "http://www.google.com/update2/response");

        writer.WriteAttributeString("protocol", "2.0");

        writer.WriteStartElement("app");
        writer.WriteAttributeString("appid", extensionId);

        writer.WriteStartElement("updatecheck");

        writer.WriteAttributeString("codebase", crxUrl);
        writer.WriteAttributeString("version", version);

        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteEndDocument();
    }

    // ==================================================
    // EDGE REGISTRY POLICY
    // ==================================================

    private static void RegisterExtension(
        BuiltExtension extension)
    {
        const string policyPath =
            @"Software\Policies\Microsoft\Edge\ExtensionInstallForcelist";

        using RegistryKey key =
            Registry.CurrentUser.CreateSubKey(policyPath)
            ?? throw new InvalidOperationException(
                "Не удалось создать раздел политик Edge.");

        string policyValue =
            $"{extension.ExtensionId};{extension.UpdateUrl}";

        // Если расширение уже зарегистрировано,
        // обновляем его запись.
        foreach (string valueName in key.GetValueNames())
        {
            string? existing =
                key.GetValue(valueName) as string;

            if (existing == null)
                continue;

            string existingId = existing.Split(';')[0];

            if (string.Equals(
                existingId,
                extension.ExtensionId,
                StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(
                    valueName,
                    policyValue,
                    RegistryValueKind.String);

                return;
            }
        }

        // Ищем свободный номер списка.
        int index = 1;

        while (key.GetValue(index.ToString()) != null)
            index++;

        key.SetValue(
            index.ToString(),
            policyValue,
            RegistryValueKind.String);
    }

    // ==================================================
    // DOMAIN CHECK
    // ==================================================

    private enum NetJoinStatus
    {
        Unknown = 0,
        Unjoined = 1,
        Workgroup = 2,
        Domain = 3
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(
        string? server,
        out IntPtr nameBuffer,
        out NetJoinStatus status);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(
        IntPtr buffer);

    private static bool IsActiveDirectoryJoined()
    {
        IntPtr buffer = IntPtr.Zero;

        try
        {
            int result = NetGetJoinInformation(
                null,
                out buffer,
                out NetJoinStatus status);

            if (result != 0)
            {
                throw new InvalidOperationException(
                    $"NetGetJoinInformation: код {result}");
            }

            return status == NetJoinStatus.Domain;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                NetApiBufferFree(buffer);
        }
    }

    // ==================================================
    // EDGE EXECUTABLE
    // ==================================================

    private static string FindEdgeExecutable(
        string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string path = ResolvePath(
                configuredPath,
                AppContext.BaseDirectory);

            if (File.Exists(path))
                return path;

            throw new FileNotFoundException(
                "EdgeExecutablePath не найден.", path);
        }

        string[] candidates =
        {
            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft", "Edge", "Application", "msedge.exe"),

            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ProgramFiles),
                "Microsoft", "Edge", "Application", "msedge.exe"),

            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Edge", "Application", "msedge.exe")
        };

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        string[] registryPaths =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe"
        };

        foreach (RegistryHive hive in new[]
                 {
                     RegistryHive.LocalMachine,
                     RegistryHive.CurrentUser
                 })
        {
            foreach (RegistryView view in new[]
                     {
                         RegistryView.Registry64,
                         RegistryView.Registry32
                     })
            {
                try
                {
                    using RegistryKey baseKey =
                        RegistryKey.OpenBaseKey(hive, view);

                    foreach (string registryPath in registryPaths)
                    {
                        using RegistryKey? key =
                            baseKey.OpenSubKey(registryPath);

                        string? value =
                            key?.GetValue(null) as string;

                        if (string.IsNullOrWhiteSpace(value))
                            continue;

                        value = Environment.ExpandEnvironmentVariables(
                            value.Trim('"'));

                        if (File.Exists(value))
                            return value;
                    }
                }
                catch
                {
                    // Переходим к следующему варианту.
                }
            }
        }

        throw new FileNotFoundException(
            "Не удалось найти Microsoft Edge.");
    }

    // ==================================================
    // PROCESS HELPERS
    // ==================================================

    private static bool IsEdgeRunning()
    {
        Process[] processes =
            Process.GetProcessesByName("msedge");

        try
        {
            return processes.Any(p =>
            {
                try
                {
                    return !p.HasExited;
                }
                catch
                {
                    return false;
                }
            });
        }
        finally
        {
            foreach (Process process in processes)
                process.Dispose();
        }
    }

    private static void StartEdge(
        string edgePath,
        string url)
    {
        var info = new ProcessStartInfo
        {
            FileName = edgePath,
            UseShellExecute = false
        };

        info.ArgumentList.Add(url);

        Process.Start(info)?.Dispose();
    }

    // ==================================================
    // FILE HELPERS
    // ==================================================

    private static string GetExtensionDirectoryName(
        string sourcePath)
    {
        string? name = Directory.GetParent(sourcePath)?.Name;

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidDataException(
                "Не удалось определить имя расширения " +
                "по родительскому каталогу версии.");
        }

        string invalidChars = new(
            Path.GetInvalidFileNameChars());

        if (name.IndexOfAny(invalidChars.ToCharArray()) >= 0)
        {
            throw new InvalidDataException(
                "Недопустимое имя каталога расширения.");
        }

        return name;
    }

    private static void CopyDirectory(
        string source,
        string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (string file in Directory.GetFiles(source))
        {
            string fileName = Path.GetFileName(file);

            string destinationFile = Path.Combine(
                destination,
                fileName);

            File.Copy(file, destinationFile, overwrite: true);
        }

        foreach (string directory in Directory.GetDirectories(source))
        {
            string directoryName =
                Path.GetFileName(directory);

            CopyDirectory(
                directory,
                Path.Combine(destination, directoryName));
        }
    }
}

// ======================================================
// CONFIG MODELS
// ======================================================

internal sealed class AppConfig
{
    public string EdgeExecutablePath { get; set; } = "";

    public bool OpenExtensionsPage { get; set; } = true;

    public List<ExtensionConfig> Extensions { get; set; } = new();
}

internal sealed class ExtensionConfig
{
    public string Path { get; set; } = "";

    public string PrivateKeyPath { get; set; } = "";
}

internal sealed class BuiltExtension
{
    public string ExtensionName { get; set; } = "";

    public string ExtensionId { get; set; } = "";

    public string Version { get; set; } = "";

    public string SourcePath { get; set; } = "";

    public string CrxPath { get; set; } = "";

    public string UpdateXmlPath { get; set; } = "";

    public string UpdateUrl { get; set; } = "";
}
