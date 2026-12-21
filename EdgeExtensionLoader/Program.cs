
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Win32;

namespace EdgeExtensionInstaller;

internal static class Program
{
    private const string DeploymentFolderName =
        "EdgeExtensionInstaller";

    private const string PolicyRegistryPath =
        @"Software\Policies\Microsoft\Edge\ExtensionInstallForcelist";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    private static int Main()
    {
        try
        {
            Run();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine("ОШИБКА:");
            Console.WriteLine(ex.Message);
            Console.WriteLine();
            Console.WriteLine(ex);
            return 1;
        }
        finally
        {
            Console.WriteLine();
            Console.WriteLine("Нажмите любую клавишу для выхода...");

            try
            {
                Console.ReadKey();
            }
            catch
            {
                // Нет интерактивной консоли.
            }
        }
    }

    private static void Run()
    {
        Console.WriteLine("========================================");
        Console.WriteLine(" Edge Extension Installer");
        Console.WriteLine("========================================");
        Console.WriteLine();

        string localAppData =
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);

        string deploymentRoot = Path.Combine(
            localAppData,
            DeploymentFolderName);

        Directory.CreateDirectory(deploymentRoot);

        Console.WriteLine(
            $"Каталог развертывания: {deploymentRoot}");

        string configPath = Path.Combine(
            AppContext.BaseDirectory,
            "config.json");

        Console.WriteLine(
            $"Конфигурация: {configPath}");

        if (!File.Exists(configPath))
        {
            CreateDefaultConfig(configPath);

            Console.WriteLine();
            Console.WriteLine("config.json не найден.");
            Console.WriteLine("Создан шаблон:");
            Console.WriteLine(configPath);
            Console.WriteLine("Заполните его и запустите программу повторно.");

            return;
        }

        AppConfig config = LoadConfig(configPath);

        if (config.Extensions == null ||
            config.Extensions.Count == 0)
        {
            throw new InvalidOperationException(
                "В config.json не указано ни одного расширения.");
        }

        string edgePath = FindEdgeExecutable(
            config.EdgeExecutablePath ?? "");

        Console.WriteLine($"Microsoft Edge: {edgePath}");

        if (!IsDomainJoined())
        {
            throw new InvalidOperationException(
                "Компьютер не обнаружен в домене Active Directory.");
        }

        if (IsEdgeRunning())
        {
            throw new InvalidOperationException(
                "Microsoft Edge запущен. Полностью закройте Edge, " +
                "включая фоновые процессы, и повторите запуск.");
        }

        foreach (ExtensionConfig extension in config.Extensions)
        {
            BuildAndInstallExtension(
                extension,
                deploymentRoot,
                edgePath);
        }

        Console.WriteLine();
        Console.WriteLine("========================================");
        Console.WriteLine("Развертывание завершено.");
        Console.WriteLine("========================================");
        Console.WriteLine();

        Console.WriteLine(
            "Исходные каталоги расширений не изменялись.");

        Console.WriteLine(
            $"Рабочие файлы сохранены в: {deploymentRoot}");

        Console.WriteLine(
            "Не удаляйте каталог развертывания: он содержит CRX, " +
            "update manifest и закрытый ключ.");

        if (config.OpenExtensionsPage)
        {
            Console.WriteLine();
            Console.WriteLine("Открываю edge://extensions/");

            Process.Start(new ProcessStartInfo
            {
                FileName = edgePath,
                Arguments = "edge://extensions/",
                UseShellExecute = true
            });
        }
    }

    private static AppConfig LoadConfig(string configPath)
    {
        try
        {
            string json = File.ReadAllText(
                configPath,
                Encoding.UTF8);

            AppConfig? config =
                JsonSerializer.Deserialize<AppConfig>(
                    json,
                    JsonOptions);

            return config ?? throw new InvalidDataException(
                "Не удалось прочитать config.json.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                "Ошибка JSON в config.json.\n" +
                $"Причина: {ex.Message}\n" +
                $"Путь: {ex.Path}\n" +
                $"Строка: {ex.LineNumber}\n" +
                $"Позиция: {ex.BytePositionInLine}\n\n" +
                "Для путей Windows используйте прямые слеши (/). " +
                "Например: D:/Extensions/qweasd/3.2.8_0\n" +
                "Либо экранируйте обратные слеши двойным символом (\\\\).",
                ex);
        }
    }

    private static void CreateDefaultConfig(string configPath)
    {
        var config = new AppConfig
        {
            EdgeExecutablePath = "",
            OpenExtensionsPage = true,
            Extensions = new List<ExtensionConfig>
            {
                new()
                {
                    Path = "D:/Extensions/qweasd/3.2.8_0",
                    PrivateKeyPath = ""
                }
            }
        };

        string json = JsonSerializer.Serialize(
            config,
            JsonOptions);

        File.WriteAllText(
            configPath,
            json,
            new UTF8Encoding(false));
    }

    private static void BuildAndInstallExtension(
        ExtensionConfig extension,
        string deploymentRoot,
        string edgePath)
    {
        Console.WriteLine();
        Console.WriteLine("----------------------------------------");
        Console.WriteLine("Обработка расширения");
        Console.WriteLine("----------------------------------------");

        if (string.IsNullOrWhiteSpace(extension.Path))
        {
            throw new InvalidDataException(
                "В конфигурации не указан Path расширения.");
        }

        string sourcePath = Path.GetFullPath(
            Environment.ExpandEnvironmentVariables(
                extension.Path));

        if (!Directory.Exists(sourcePath))
        {
            throw new DirectoryNotFoundException(
                $"Каталог расширения не найден: {sourcePath}");
        }

        string sourceManifestPath = Path.Combine(
            sourcePath,
            "manifest.json");

        if (!File.Exists(sourceManifestPath))
        {
            throw new FileNotFoundException(
                "В каталоге расширения отсутствует manifest.json.",
                sourceManifestPath);
        }

        DirectoryInfo? parentDirectory =
            Directory.GetParent(sourcePath);

        if (parentDirectory == null)
        {
            throw new InvalidOperationException(
                "Не удалось определить имя расширения.");
        }

        // Имя берётся из родительского каталога.
        // Например:
        // D:/Extensions/qweasd/3.2.8_0
        // Имя расширения: qweasd

        string extensionName = parentDirectory.Name;

        Console.WriteLine($"Имя: {extensionName}");
        Console.WriteLine($"Исходный каталог: {sourcePath}");

        // Защита от случайного удаления или копирования
        // каталога развертывания внутрь исходного каталога.
        EnsureNoDirectoryOverlap(
            sourcePath,
            deploymentRoot);

        JsonObject manifest = ReadManifest(
            sourceManifestPath);

        string version = GetManifestString(
            manifest,
            "version");

        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidDataException(
                "В manifest.json отсутствует version.");
        }

        string manifestVersion = GetManifestString(
            manifest,
            "manifest_version");

        if (manifestVersion != "2" &&
            manifestVersion != "3")
        {
            throw new InvalidDataException(
                $"Неподдерживаемый manifest_version: {manifestVersion}");
        }

        Console.WriteLine($"Версия: {version}");
        Console.WriteLine($"Manifest version: {manifestVersion}");

        string extensionRoot = Path.Combine(
            deploymentRoot,
            extensionName);

        string copiedSourcePath = Path.Combine(
            extensionRoot,
            "source");

        string stagingSourcePath = Path.Combine(
            extensionRoot,
            "source_build");

        string keyPath = Path.Combine(
            extensionRoot,
            "private-key.pem");

        string updatesXmlPath = Path.Combine(
            extensionRoot,
            "updates.xml");

        string crxPath = copiedSourcePath + ".crx";

        Directory.CreateDirectory(extensionRoot);

        // Старую рабочую копию удаляем только из каталога
        // развертывания, исходный каталог не затрагиваем.
        DeleteDirectoryIfExists(stagingSourcePath);

        Console.WriteLine();
        Console.WriteLine("Создаю отдельную рабочую копию расширения.");

        CopyDirectory(
            sourcePath,
            stagingSourcePath);

        Console.WriteLine(
            $"Рабочая копия: {stagingSourcePath}");

        // Генерируем собственную пару ключей либо используем
        // уже созданную ранее пару из каталога развертывания.
        //
        // PrivateKeyPath из старого config.json намеренно
        // не используется: теперь ID создаётся установщиком.

        if (!string.IsNullOrWhiteSpace(extension.PrivateKeyPath))
        {
            Console.WriteLine(
                "PrivateKeyPath из старой конфигурации игнорируется. " +
                "Будет использован собственный ключ установщика.");
        }

        using RSA privateRsa = LoadOrCreateManagedKey(
            keyPath);

        byte[] publicKey =
            privateRsa.ExportSubjectPublicKeyInfo();

        string extensionId =
            CalculateExtensionId(publicKey);

        Console.WriteLine();
        Console.WriteLine("Используется собственная пара RSA-ключей.");
        Console.WriteLine($"Файл ключа: {keyPath}");
        Console.WriteLine($"Новый ID расширения: {extensionId}");

        // Меняем manifest только в staging-копии.
        string copiedManifestPath = Path.Combine(
            stagingSourcePath,
            "manifest.json");

        manifest["key"] = Convert.ToBase64String(publicKey);

        string updatesXmlUri =
            new Uri(Path.GetFullPath(updatesXmlPath)).AbsoluteUri;

        manifest["update_url"] = updatesXmlUri;

        File.WriteAllText(
            copiedManifestPath,
            manifest.ToJsonString(JsonOptions),
            new UTF8Encoding(false));

        Console.WriteLine();
        Console.WriteLine("manifest.json в рабочей копии обновлён.");
        Console.WriteLine("Исходный manifest.json не изменялся.");

        // Сначала упаковываем временную рабочую копию.
        // Старый установленный CRX при неудаче не удаляется.
        string stagingCrxPath =
            stagingSourcePath + ".crx";

        if (File.Exists(stagingCrxPath))
        {
            File.Delete(stagingCrxPath);
        }

        PackExtension(
            edgePath,
            stagingSourcePath,
            keyPath);

        if (!File.Exists(stagingCrxPath))
        {
            throw new FileNotFoundException(
                "Microsoft Edge не создал CRX-файл.",
                stagingCrxPath);
        }

        ValidateCrxFile(stagingCrxPath);

        Console.WriteLine(
            $"CRX успешно создан: {stagingCrxPath}");

        string crxUri =
            new Uri(Path.GetFullPath(crxPath)).AbsoluteUri;

        // Сохраняем новую сборку в постоянные deployment-пути.
        ReplaceDeploymentArtifacts(
            stagingSourcePath,
            stagingCrxPath,
            copiedSourcePath,
            crxPath);

        Console.WriteLine(
            $"Рабочая копия сохранена: {copiedSourcePath}");

        Console.WriteLine(
            $"CRX сохранён: {crxPath}");

        WriteUpdateManifest(
            updatesXmlPath,
            extensionId,
            version,
            crxUri);

        Console.WriteLine(
            $"Update manifest создан: {updatesXmlPath}");

        RegisterForceInstallPolicy(
            extensionId,
            updatesXmlUri);

        Console.WriteLine(
            "ExtensionInstallForcelist зарегистрирована.");
    }

    private static RSA LoadOrCreateManagedKey(string keyPath)
    {
        string? directory = Path.GetDirectoryName(keyPath);

        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException(
                "Не удалось определить каталог для закрытого ключа.");
        }

        Directory.CreateDirectory(directory);

        if (File.Exists(keyPath))
        {
            Console.WriteLine(
                "Найдена ранее созданная пара ключей. " +
                "Повторно использую её.");

            return LoadPrivateKey(keyPath);
        }

        Console.WriteLine(
            "Собственная пара ключей ещё не создана. Генерирую RSA-2048.");

        string temporaryKeyPath =
            keyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            using (RSA rsa = RSA.Create(2048))
            {
                string pem = rsa.ExportPkcs8PrivateKeyPem();

                File.WriteAllText(
                    temporaryKeyPath,
                    pem,
                    new UTF8Encoding(false));
            }

            File.Move(
                temporaryKeyPath,
                keyPath);

            Console.WriteLine(
                "Новая пара ключей сохранена.");
        }
        finally
        {
            if (File.Exists(temporaryKeyPath))
            {
                File.Delete(temporaryKeyPath);
            }
        }

        return LoadPrivateKey(keyPath);
    }

    private static RSA LoadPrivateKey(string keyPath)
    {
        string pem = File.ReadAllText(
            keyPath,
            Encoding.UTF8);

        RSA rsa = RSA.Create();

        try
        {
            // Поддерживаются PKCS#8 и PKCS#1:
            // BEGIN PRIVATE KEY
            // BEGIN RSA PRIVATE KEY

            rsa.ImportFromPem(pem);

            RSAParameters parameters =
                rsa.ExportParameters(false);

            if (parameters.Modulus == null ||
                parameters.Exponent == null)
            {
                throw new CryptographicException(
                    "В PEM отсутствуют параметры RSA-ключа.");
            }

            return rsa;
        }
        catch (Exception ex)
        {
            rsa.Dispose();

            throw new InvalidDataException(
                "Не удалось прочитать закрытый RSA-ключ.\n" +
                $"Файл: {keyPath}\n" +
                $"Причина: {ex.Message}",
                ex);
        }
    }

    private static JsonObject ReadManifest(string manifestPath)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(
                File.ReadAllText(
                    manifestPath,
                    Encoding.UTF8));

            return node as JsonObject
                ?? throw new InvalidDataException(
                    "Корневой объект manifest.json должен быть JSON-объектом.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Ошибка чтения manifest.json: {ex.Message}",
                ex);
        }
    }

    private static string GetManifestString(
        JsonObject manifest,
        string propertyName)
    {
        return manifest[propertyName]?.ToString() ?? "";
    }

    private static string CalculateExtensionId(byte[] publicKeyDer)
    {
        // ID расширения Chromium:
        // SHA-256 от DER SubjectPublicKeyInfo,
        // первые 16 байт, каждый полубайт преобразуется в a-p.

        byte[] hash = SHA256.HashData(publicKeyDer);

        var result = new StringBuilder(32);

        for (int i = 0; i < 16; i++)
        {
            result.Append((char)('a' + (hash[i] >> 4)));
            result.Append((char)('a' + (hash[i] & 0x0F)));
        }

        return result.ToString();
    }

    private static void CopyDirectory(
        string source,
        string destination)
    {
        FileAttributes sourceAttributes =
            File.GetAttributes(source);

        if ((sourceAttributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException(
                $"Исходный каталог является ссылкой или reparse point: {source}");
        }

        Directory.CreateDirectory(destination);

        foreach (string file in Directory.GetFiles(source))
        {
            FileAttributes attributes =
                File.GetAttributes(file);

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException(
                    $"В исходной папке обнаружена файловая ссылка: {file}");
            }

            string targetFile = Path.Combine(
                destination,
                Path.GetFileName(file));

            File.Copy(
                file,
                targetFile,
                true);
        }

        foreach (string directory in Directory.GetDirectories(source))
        {
            FileAttributes attributes =
                File.GetAttributes(directory);

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException(
                    $"В исходной папке обнаружена ссылка на каталог: {directory}");
            }

            string targetDirectory = Path.Combine(
                destination,
                Path.GetFileName(directory));

            CopyDirectory(
                directory,
                targetDirectory);
        }
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        // Эта функция вызывается только для рабочих каталогов
        // внутри EdgeExtensionInstaller, не для исходного каталога.

        foreach (string file in Directory.GetFiles(path))
        {
            FileAttributes attributes =
                File.GetAttributes(file);

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                File.Delete(file);
                continue;
            }

            File.SetAttributes(
                file,
                FileAttributes.Normal);

            File.Delete(file);
        }

        foreach (string directory in Directory.GetDirectories(path))
        {
            FileAttributes attributes =
                File.GetAttributes(directory);

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(directory);
                continue;
            }

            DeleteDirectoryIfExists(directory);
        }

        File.SetAttributes(
            path,
            FileAttributes.Directory);

        Directory.Delete(path);
    }

    private static void ReplaceDeploymentArtifacts(
        string stagingSourcePath,
        string stagingCrxPath,
        string finalSourcePath,
        string finalCrxPath)
    {
        string suffix =
            ".backup_" + Guid.NewGuid().ToString("N");

        string backupSourcePath =
            finalSourcePath + suffix;

        string backupCrxPath =
            finalCrxPath + suffix;

        bool oldSourceMoved = false;
        bool oldCrxMoved = false;

        bool newSourceMoved = false;
        bool newCrxMoved = false;

        try
        {
            if (Directory.Exists(finalSourcePath))
            {
                Directory.Move(
                    finalSourcePath,
                    backupSourcePath);

                oldSourceMoved = true;
            }

            if (File.Exists(finalCrxPath))
            {
                File.Move(
                    finalCrxPath,
                    backupCrxPath);

                oldCrxMoved = true;
            }

            Directory.Move(
                stagingSourcePath,
                finalSourcePath);

            newSourceMoved = true;

            File.Move(
                stagingCrxPath,
                finalCrxPath);

            newCrxMoved = true;
        }
        catch
        {
            // При ошибке возвращаем прежнюю рабочую сборку.

            if (newCrxMoved && File.Exists(finalCrxPath))
            {
                File.Delete(finalCrxPath);
            }

            if (newSourceMoved &&
                Directory.Exists(finalSourcePath))
            {
                DeleteDirectoryIfExists(finalSourcePath);
            }

            if (oldSourceMoved &&
                Directory.Exists(backupSourcePath))
            {
                Directory.Move(
                    backupSourcePath,
                    finalSourcePath);
            }

            if (oldCrxMoved &&
                File.Exists(backupCrxPath))
            {
                File.Move(
                    backupCrxPath,
                    finalCrxPath);
            }

            throw;
        }

        // Новая сборка установлена в deployment-каталог.
        // Резервные копии старой deployment-сборки больше не нужны.

        if (Directory.Exists(backupSourcePath))
        {
            DeleteDirectoryIfExists(backupSourcePath);
        }

        if (File.Exists(backupCrxPath))
        {
            File.Delete(backupCrxPath);
        }
    }

    private static void EnsureNoDirectoryOverlap(
        string sourcePath,
        string deploymentRoot)
    {
        if (AreDirectoriesNested(
            sourcePath,
            deploymentRoot))
        {
            throw new InvalidOperationException(
                "Исходный каталог расширения и каталог развертывания " +
                "пересекаются.\n\n" +
                $"Исходный каталог: {sourcePath}\n" +
                $"Каталог развертывания: {deploymentRoot}\n\n" +
                "Разместите исходное расширение отдельно от " +
                "EdgeExtensionInstaller. Операция отменена, " +
                "чтобы исключить изменение исходных файлов.");
        }
    }

    private static bool AreDirectoriesNested(
        string first,
        string second)
    {
        return IsSameOrChild(first, second) ||
               IsSameOrChild(second, first);
    }

    private static bool IsSameOrChild(
        string parent,
        string candidate)
    {
        string normalizedParent =
            Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(parent));

        string normalizedCandidate =
            Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(candidate));

        if (string.Equals(
            normalizedParent,
            normalizedCandidate,
            StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string prefix = Path.EndsInDirectorySeparator(
            normalizedParent)
            ? normalizedParent
            : normalizedParent + Path.DirectorySeparatorChar;

        return normalizedCandidate.StartsWith(
            prefix,
            StringComparison.OrdinalIgnoreCase);
    }

    private static void PackExtension(
        string edgePath,
        string sourcePath,
        string keyPath)
    {
        Console.WriteLine();
        Console.WriteLine("Упаковка CRX3...");

        string tempProfile = Path.Combine(
            Path.GetTempPath(),
            "EdgeExtensionPack_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempProfile);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = edgePath,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            startInfo.ArgumentList.Add(
                "--pack-extension=" + sourcePath);

            startInfo.ArgumentList.Add(
                "--pack-extension-key=" + keyPath);

            startInfo.ArgumentList.Add(
                "--user-data-dir=" + tempProfile);

            startInfo.ArgumentList.Add("--no-first-run");
            startInfo.ArgumentList.Add("--no-default-browser-check");

            using Process? process = Process.Start(startInfo);

            if (process == null)
            {
                throw new InvalidOperationException(
                    "Не удалось запустить Edge для упаковки CRX.");
            }

            if (!process.WaitForExit(90000))
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                    // Игнорируем ошибку завершения.
                }

                throw new TimeoutException(
                    "Edge не завершил упаковку CRX за 90 секунд.");
            }

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "Edge завершил упаковку CRX с ошибкой.\n" +
                    $"Код завершения: {process.ExitCode}");
            }
        }
        finally
        {
            try
            {
                DeleteDirectoryIfExists(tempProfile);
            }
            catch
            {
                // Временный профиль можно удалить вручную.
            }
        }
    }

    private static void ValidateCrxFile(string crxPath)
    {
        using FileStream stream = File.OpenRead(crxPath);

        if (stream.Length < 8)
        {
            throw new InvalidDataException(
                "Созданный CRX-файл слишком мал или повреждён.");
        }

        byte[] header = new byte[8];

        int bytesRead = stream.Read(
            header,
            0,
            header.Length);

        if (bytesRead != 8)
        {
            throw new InvalidDataException(
                "Не удалось прочитать заголовок CRX.");
        }

        string magic = Encoding.ASCII.GetString(
            header,
            0,
            4);

        uint crxVersion = BitConverter.ToUInt32(
            header,
            4);

        if (magic != "Cr24")
        {
            throw new InvalidDataException(
                "Созданный файл не является CRX.");
        }

        if (crxVersion != 3)
        {
            throw new InvalidDataException(
                $"Ожидался CRX3, получен CRX{crxVersion}.");
        }
    }

    private static void WriteUpdateManifest(
        string xmlPath,
        string extensionId,
        string version,
        string crxUri)
    {
        XNamespace ns =
            "http://www.google.com/update2/response";

        var document = new XDocument(
            new XElement(
                ns + "gupdate",
                new XAttribute("protocol", "2.0"),

                new XElement(
                    ns + "app",
                    new XAttribute("appid", extensionId),

                    new XElement(
                        ns + "updatecheck",
                        new XAttribute("codebase", crxUri),
                        new XAttribute("version", version)))));

        document.Save(xmlPath);
    }

    private static void RegisterForceInstallPolicy(
        string extensionId,
        string updateManifestUri)
    {
        using RegistryKey key =
            Registry.CurrentUser.CreateSubKey(
                PolicyRegistryPath)
            ?? throw new InvalidOperationException(
                "Не удалось открыть раздел политик Microsoft Edge в HKCU.");

        string policyValue =
            extensionId + ";" + updateManifestUri;

        string? existingValueName = null;

        foreach (string valueName in key.GetValueNames())
        {
            string? existingData =
                key.GetValue(valueName) as string;

            if (string.IsNullOrWhiteSpace(existingData))
            {
                continue;
            }

            string existingId =
                existingData.Split(';', 2)[0];

            if (string.Equals(
                existingId,
                extensionId,
                StringComparison.OrdinalIgnoreCase))
            {
                existingValueName = valueName;
                break;
            }
        }

        if (existingValueName == null)
        {
            int index = 1;

            while (key.GetValue(index.ToString()) != null)
            {
                index++;
            }

            existingValueName = index.ToString();
        }

        key.SetValue(
            existingValueName,
            policyValue,
            RegistryValueKind.String);

        Console.WriteLine();
        Console.WriteLine("Записана политика Edge:");
        Console.WriteLine(
            $"{existingValueName} = {policyValue}");
    }

    private static string FindEdgeExecutable(
        string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string fullPath = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(
                    configuredPath.Trim().Trim('"')));

            if (File.Exists(fullPath))
            {
                return fullPath;
            }

            throw new FileNotFoundException(
                "EdgeExecutablePath указан неверно.",
                fullPath);
        }

        var candidates = new List<string>();

        string programFiles = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFiles);

        string programFilesX86 = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFilesX86);

        string localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);

        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            candidates.Add(Path.Combine(
                programFilesX86,
                "Microsoft",
                "Edge",
                "Application",
                "msedge.exe"));
        }

        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            candidates.Add(Path.Combine(
                programFiles,
                "Microsoft",
                "Edge",
                "Application",
                "msedge.exe"));
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(Path.Combine(
                localAppData,
                "Microsoft",
                "Edge",
                "Application",
                "msedge.exe"));
        }

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        using RegistryKey? appPaths =
            Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe");

        string? registryPath =
            appPaths?.GetValue(null) as string;

        if (!string.IsNullOrWhiteSpace(registryPath))
        {
            registryPath = registryPath.Trim().Trim('"');

            if (File.Exists(registryPath))
            {
                return registryPath;
            }
        }

        throw new FileNotFoundException(
            "Не удалось найти msedge.exe. " +
            "Укажите EdgeExecutablePath в config.json.");
    }

    private static bool IsEdgeRunning()
    {
        Process[] processes =
            Process.GetProcessesByName("msedge");

        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static bool IsDomainJoined()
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
                return false;
            }

            return status == NetJoinStatus.NetSetupDomainName;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                NetApiBufferFree(buffer);
            }
        }
    }

    private enum NetJoinStatus
    {
        NetSetupUnknownStatus = 0,
        NetSetupUnjoined = 1,
        NetSetupWorkgroupName = 2,
        NetSetupDomainName = 3
    }

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(
        string? server,
        out IntPtr nameBuffer,
        out NetJoinStatus bufferType);

    [DllImport("Netapi32.dll")]
    private static extern int NetApiBufferFree(
        IntPtr buffer);

    private sealed class AppConfig
    {
        public string EdgeExecutablePath { get; set; } = "";

        public bool OpenExtensionsPage { get; set; } = true;

        public List<ExtensionConfig> Extensions { get; set; } =
            new();
    }

    private sealed class ExtensionConfig
    {
        public string Path { get; set; } = "";

        // Оставлено для совместимости со старым config.json.
        // В режиме генерации собственного ID это поле игнорируется.
        public string PrivateKeyPath { get; set; } = "";
    }
}
