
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
    private const string DeploymentFolder = "EdgeExtensionInstaller";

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
            Console.WriteLine("====================================");
            Console.WriteLine("ОШИБКА");
            Console.WriteLine("====================================");
            Console.WriteLine(ex);
            return 1;
        }
    }

    private static int Run()
    {
        Console.WriteLine("EDGE EXTENSION INSTALLER");
        Console.WriteLine("========================");
        Console.WriteLine();

        // --------------------------------------------------
        // 1. Создаём рабочий каталог СРАЗУ.
        // --------------------------------------------------

        string localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);

        string deploymentRoot = Path.Combine(
            localAppData,
            DeploymentFolder);

        Directory.CreateDirectory(deploymentRoot);

        Console.WriteLine($"Рабочий каталог: {deploymentRoot}");
        Console.WriteLine($"Каталог приложения: {AppContext.BaseDirectory}");

        // --------------------------------------------------
        // 2. Загружаем конфигурацию.
        // --------------------------------------------------

        string configPath = Path.Combine(
            AppContext.BaseDirectory,
            ConfigFileName);

        Console.WriteLine($"Конфигурация: {configPath}");
        Console.WriteLine($"Конфигурация существует: {File.Exists(configPath)}");
        Console.WriteLine();

        if (!File.Exists(configPath))
        {
            CreateDefaultConfig(configPath);

            Console.WriteLine("Создан config.json.");
            Console.WriteLine("Заполните конфигурацию и запустите программу повторно.");

            return 0;
        }

        AppConfig config = LoadConfig(configPath);

        if (config.Extensions.Count == 0)
            throw new InvalidOperationException(
                "В config.json не указано ни одного расширения.");

        // --------------------------------------------------
        // 3. Проверяем Edge.
        // --------------------------------------------------

        string edgePath = FindEdgeExecutable(
            config.EdgeExecutablePath);

        Console.WriteLine($"Microsoft Edge: {edgePath}");

        if (IsEdgeRunning())
        {
            Console.WriteLine();
            Console.WriteLine("Edge уже запущен.");
            Console.WriteLine("Полностью закройте браузер и повторите запуск.");

            return 2;
        }

        // --------------------------------------------------
        // 4. Проверяем домен.
        // --------------------------------------------------

        bool domainJoined = IsActiveDirectoryJoined();

        Console.WriteLine(
            $"Присоединение к Active Directory: {domainJoined}");

        Console.WriteLine();

        if (!domainJoined)
        {
            Console.WriteLine(
                "Внимание: компьютер не обнаружен в Active Directory.");

            Console.WriteLine(
                "Пакеты будут подготовлены, но автоматическая " +
                "принудительная установка будет пропущена.");
        }

        // --------------------------------------------------
        // 5. Собираем расширения.
        // --------------------------------------------------

        var builtExtensions = new List<BuiltExtension>();

        var extensionNames = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        foreach (ExtensionConfig extension in config.Extensions)
        {
            string sourcePath = ResolvePath(
                extension.Path,
                Path.GetDirectoryName(configPath)!);

            string extensionName = GetExtensionDirectoryName(
                sourcePath);

            if (!extensionNames.Add(extensionName))
            {
                throw new InvalidOperationException(
                    $"Повторное имя расширения: {extensionName}");
            }

            Console.WriteLine("------------------------------------");
            Console.WriteLine($"Расширение: {extensionName}");
            Console.WriteLine($"Исходный путь: {sourcePath}");

            BuiltExtension result = BuildExtension(
                sourcePath,
                extensionName,
                extension.PrivateKeyPath,
                deploymentRoot,
                edgePath,
                Path.GetDirectoryName(configPath)!);

            builtExtensions.Add(result);

            Console.WriteLine($"ID: {result.ExtensionId}");
            Console.WriteLine($"Версия: {result.Version}");
            Console.WriteLine($"CRX: {result.CrxPath}");
            Console.WriteLine($"XML: {result.UpdateXmlPath}");
            Console.WriteLine("Сборка завершена.");
            Console.WriteLine();
        }

        // --------------------------------------------------
        // 6. Регистрируем расширения.
        // --------------------------------------------------

        if (!domainJoined)
        {
            Console.WriteLine(
                "Автоматическая установка пропущена.");

            return 3;
        }

        foreach (BuiltExtension extension in builtExtensions)
        {
            RegisterExtension(extension);

            Console.WriteLine(
                $"Зарегистрировано в политике Edge: {extension.ExtensionName}");
        }

        // --------------------------------------------------
        // 7. Запускаем Edge.
        // --------------------------------------------------

        if (config.OpenExtensionsPage)
        {
            Console.WriteLine();
            Console.WriteLine("Запуск Edge...");

            StartEdge(edgePath, "edge://extensions/");
        }

        Console.WriteLine();
        Console.WriteLine("====================================");
        Console.WriteLine("ОБРАБОТКА ЗАВЕРШЕНА");
        Console.WriteLine("====================================");
        Console.WriteLine();

        Console.WriteLine(
            "Проверьте установку на странице edge://extensions/");

        Console.WriteLine(
            "Также проверьте edge://policy/ на наличие ExtensionInstallForcelist.");

        return 0;
    }

    // ==================================================
    // CONFIGURATION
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
                    Path = @"D:\Plugins\our_extension\3.2.8_0",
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
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("Пустой путь в конфигурации.");

        path = Environment.ExpandEnvironmentVariables(path.Trim());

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

        string manifestPath = Path.Combine(
            sourcePath,
            "manifest.json");

        if (!File.Exists(manifestPath))
            throw new FileNotFoundException(
                "В каталоге отсутствует manifest.json.",
                manifestPath);

        JsonObject manifest = ReadManifest(manifestPath);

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

        if (!string.IsNullOrWhiteSpace(keyDirectory))
            Directory.CreateDirectory(keyDirectory);

        Console.WriteLine("Копирование исходников...");

        if (Directory.Exists(stagedSource))
            Directory.Delete(stagedSource, true);

        CopyDirectory(sourcePath, stagedSource);

        // Создаём или проверяем постоянный ключ.
        Console.WriteLine("Проверка ключа подписи...");

        EnsurePrivateKey(keyPath);

        byte[] publicKey;

        using (RSA rsa = RSA.Create())
        {
            rsa.ImportFromPem(File.ReadAllText(keyPath));

            publicKey = rsa.ExportSubjectPublicKeyInfo();
        }

        // Проверяем существующий публичный ключ в манифесте.
        ValidateManifestKey(manifest, publicKey);

        string extensionId = CalculateExtensionId(publicKey);

        Console.WriteLine($"Вычисленный ID: {extensionId}");

        // URL локального update manifest.
        string updateUrl = new Uri(updateXmlPath).AbsoluteUri;

        // Записываем update_url в копию манифеста.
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

        // Удаляем предыдущий пакет.
        if (File.Exists(crxPath))
            File.Delete(crxPath);

        Console.WriteLine("Упаковка CRX...");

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
                "CRX не был создан.");
        }

        Console.WriteLine(
            $"Размер CRX: {new FileInfo(crxPath).Length} байт");

        // Формируем XML.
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

        string? key = manifest["key"]!.GetValue<string>();

        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidDataException(
                "Некорректный key в manifest.json.");

        byte[] manifestPublicKey =
            Convert.FromBase64String(key);

        if (!manifestPublicKey.SequenceEqual(publicKey))
        {
            throw new InvalidOperationException(
                "Публичный ключ в manifest.json не совпадает " +
                "с ключом PrivateKeyPath. Используйте исходный " +
                "закрытый ключ расширения.");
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

            Console.WriteLine("Используется существующий ключ.");

            return;
        }

        using (RSA rsa = RSA.Create(2048))
        {
            File.WriteAllText(
                path,
                rsa.ExportPkcs8PrivateKeyPem(),
                new UTF8Encoding(false));
        }

        Console.WriteLine($"Создан новый ключ: {path}");
    }

    // ==================================================
    // EXTENSION ID
    // ==================================================

    private static string CalculateExtensionId(byte[] publicKey)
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

            info.ArgumentList.Add(
                $"--user-data-dir={tempProfile}");

            info.ArgumentList.Add("--no-first-run");

            using Process process = Process.Start(info)
                ?? throw new InvalidOperationException(
                    "Не удалось запустить упаковщик Edge.");

            Console.WriteLine(
                "Ожидание завершения упаковки (до 60 секунд)...");

            bool exited = process.WaitForExit(60000);

            if (!exited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();

                throw new TimeoutException(
                    "Упаковщик Edge не завершился за 60 секунд.");
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Упаковщик Edge завершился с кодом {process.ExitCode}.");
            }

            if (!File.Exists(crxPath) ||
                new FileInfo(crxPath).Length == 0)
            {
                throw new InvalidOperationException(
                    "Edge завершился, но CRX не появился. " +
                    "Возможно, текущая версия Edge не поддерживает " +
                    "параметр --pack-extension.");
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
                    Console.WriteLine(
                        $"Не удалось удалить временный каталог: {tempProfile}");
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

        writer.WriteAttributeString(
            "appid",
            extensionId);

        writer.WriteStartElement("updatecheck");

        writer.WriteAttributeString(
            "codebase",
            crxUrl);

        writer.WriteAttributeString(
            "version",
            version);

        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteEndDocument();
    }

    // ==================================================
    // REGISTRY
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

        // Проверяем, не зарегистрировано ли расширение ранее.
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

                Console.WriteLine(
                    $"Обновлена регистрация: {valueName}");

                return;
            }
        }

        // Находим свободный номер.
        int index = 1;

        while (key.GetValue(index.ToString()) != null)
            index++;

        key.SetValue(
            index.ToString(),
            policyValue,
            RegistryValueKind.String);

        Console.WriteLine(
            $"Создана запись реестра: {index}");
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
                    $"NetGetJoinInformation вернул код {result}.");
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
    // EDGE SEARCH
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

                    using RegistryKey? key =
                        baseKey.OpenSubKey(
                            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe");

                    string? path = key?.GetValue(null) as string;

                    if (string.IsNullOrWhiteSpace(path))
                        continue;

                    path = Environment.ExpandEnvironmentVariables(
                        path.Trim('"'));

                    if (File.Exists(path))
                        return path;
                }
                catch
                {
                    // Пробуем следующую ветку.
                }
            }
        }

        throw new FileNotFoundException(
            "Не удалось найти Microsoft Edge. " +
            "Укажите EdgeExecutablePath вручную.");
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
            return processes.Any(process =>
            {
                try
                {
                    return !process.HasExited;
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
    // DIRECTORY HELPERS
    // ==================================================

    private static string GetExtensionDirectoryName(
        string sourcePath)
    {
        string? name = Directory.GetParent(sourcePath)?.Name;

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidDataException(
                "Не удалось определить имя расширения.");
        }

        if (name.IndexOfAny(
            Path.GetInvalidFileNameChars()) >= 0)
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

            File.Copy(
                file,
                destinationFile,
                overwrite: true);
        }

        foreach (string directory in Directory.GetDirectories(source))
        {
            string directoryName = Path.GetFileName(directory);

            CopyDirectory(
                directory,
                Path.Combine(destination, directoryName));
        }
    }
}

// ======================================================
// CONFIGURATION MODELS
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

// ======================================================
// BUILD RESULT
// ======================================================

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
