using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mermer.LicenseGenerator;

internal class Program
{
    // Папка для ключей и истории на Рабочем столе текущего пользователя
    private static readonly string StorageFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        "Mermer_License_Data");

    private static readonly string PrivateKeyFile = Path.Combine(StorageFolder, "leon_ecdsa_private.key");
    private static readonly string PublicKeyFile = Path.Combine(StorageFolder, "ecdsa_public_key.txt");
    private static readonly string HistoryFile = Path.Combine(StorageFolder, "license_history.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    static void Main(string[] args)
    {
        Console.Title = "Mermer ERP — ECDSA License Generator";
        EnsureStorageAndKeysGenerated();

        while (true)
        {
            Console.Clear();
            Console.WriteLine("=================================================");
            Console.WriteLine("      MERMER ERP: ECDSA ГЕНЕРАТОР (P-256)        ");
            Console.WriteLine("=================================================");
            Console.WriteLine("1. Онлайн-ключ: Главный ПК (Клиент + Сервер)");
            Console.WriteLine("2. Онлайн-ключ: Дополнительная касса (Только Клиент)");
            Console.WriteLine("3. Онлайн-ключ: Все модули (Клиент + Сервер + Синхро + Мобильный)");
            Console.WriteLine("4. Онлайн-ключ: Только Синхронизация (VDS)");
            Console.WriteLine("5. Онлайн-ключ: Мобильный клиент (Телефон)");
            Console.WriteLine("6. История выданных ключей");
            Console.WriteLine("0. Выход");
            Console.WriteLine("-------------------------------------------------");
            Console.WriteLine($"[Хранилище]: {StorageFolder}");
            Console.WriteLine("-------------------------------------------------");
            Console.Write("Выберите действие: ");

            var choice = Console.ReadLine()?.Trim();
            if (choice == "0") break;

            if (choice == "6")
            {
                ShowHistory();
                continue;
            }

            if (choice != "1" && choice != "2" && choice != "3" && choice != "4" && choice != "5")
            {
                Console.WriteLine("\n[ОШИБКА] Неизвестное действие.");
                Console.WriteLine("Нажмите Enter для продолжения...");
                Console.ReadLine();
                continue;
            }

            Console.Write("\nВведите MachineId точки (или ANY): ");
            var machineId = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(machineId)) machineId = "ANY";

            Console.Write("Срок действия в днях (по умолчанию 30): ");
            var daysStr = Console.ReadLine()?.Trim();
            int days = int.TryParse(daysStr, out int d) && d > 0 ? d : 30;
            var validTill = DateTime.UtcNow.AddDays(days).ToString("yyyy-MM-dd");

            // Проверка имени клиента по истории с возможностью изменить или продолжить
            string clientName = PromptClientNameWithDuplicateCheck();
            if (string.IsNullOrEmpty(clientName))
            {
                continue;
            }

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportECPrivateKey(File.ReadAllBytes(PrivateKeyFile), out _);

            string moduleCode = choice switch
            {
                "1" => "cs",
                "2" => "c",
                "4" => "sync",
                "5" => "mobile",
                _ => "all"
            };

            string typeName = choice switch
            {
                "1" => "Главный ПК (Клиент + Сервер)",
                "2" => "Доп. касса (Клиент)",
                "3" => "Все модули",
                "4" => "Синхронизация (VDS)",
                "5" => "Мобильный клиент (Телефон)",
                _ => "Все модули"
            };

            var payloadJson = $"{{\"m\":\"{moduleCode}\",\"v\":\"{validTill}\",\"h\":\"{machineId}\",\"c\":\"{clientName}\"}}";
            var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);

            // Цифровая подпись ECDSA P-256 (64 байта)
            var signatureBytes = ecdsa.SignData(payloadBytes, HashAlgorithmName.SHA256);
            var token = $"{Base64UrlEncode(payloadBytes)}.{Base64UrlEncode(signatureBytes)}";

            // Сохранение записи в историю на Рабочем столе
            SaveToHistory(new LicenseHistoryItem
            {
                IssuedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ClientName = clientName,
                TypeName = typeName,
                ModuleCode = moduleCode,
                Days = days,
                ValidTill = validTill,
                MachineId = machineId,
                Token = token
            });

            Console.WriteLine("\n" + new string('-', 70));
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"СГЕНЕРИРОВАННЫЙ КЛЮЧ (ДЛИНА: {token.Length} СИМВОЛОВ):");
            Console.ResetColor();
            Console.WriteLine(token);
            Console.WriteLine(new string('-', 70));
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"[OK] Запись сохранена в: {HistoryFile}");
            Console.ResetColor();

            Console.WriteLine("\nНажмите Enter для продолжения...");
            Console.ReadLine();
        }
    }

    private static string PromptClientNameWithDuplicateCheck()
    {
        var history = LoadHistory();

        while (true)
        {
            Console.Write("Имя клиента / Магазин: ");
            var clientName = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(clientName)) clientName = "Client";

            bool nameExists = history.Any(h => string.Equals(h.ClientName, clientName, StringComparison.OrdinalIgnoreCase));

            if (nameExists)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"\n[ВНИМАНИЕ] Клиент/магазин с именем \"{clientName}\" уже существует в истории.");
                Console.ResetColor();
                Console.WriteLine("1. Изменить имя");
                Console.WriteLine("2. Продолжить с этим именем (выдать новый ключ существующему клиенту)");
                Console.WriteLine("0. Отмена (вернуться в главное меню)");
                Console.Write("Ваш выбор: ");

                var ans = Console.ReadLine()?.Trim();

                if (ans == "1")
                {
                    Console.WriteLine();
                    continue;
                }
                if (ans == "2")
                {
                    return clientName;
                }
                return string.Empty;
            }

            return clientName;
        }
    }

    private static void ShowHistory()
    {
        Console.Clear();
        Console.WriteLine("==========================================================================================================");
        Console.WriteLine("                                   ИСТОРИЯ ВЫДАННЫХ ЛИЦЕНЗИЙ                                              ");
        Console.WriteLine("==========================================================================================================");

        var history = LoadHistory();

        if (history.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine("История пуста. Ключи еще не создавались.");
            Console.ResetColor();
        }
        else
        {
            int index = 1;
            foreach (var item in history.OrderByDescending(h => h.IssuedAt))
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine($"#{index++} | Клиент / Магазин: {item.ClientName}");
                Console.ResetColor();
                Console.WriteLine($"   Тип: {item.TypeName} (код: {item.ModuleCode})");
                Console.WriteLine($"   Срок: {item.Days} дн. | Дата окончания: {item.ValidTill} | Дата выдачи: {item.IssuedAt}");
                Console.WriteLine($"   MachineId: {item.MachineId}");
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"   Ключ: {item.Token}");
                Console.ResetColor();
                Console.WriteLine(new string('-', 106));
            }

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"Всего выданных лицензий: {history.Count}");
            Console.ResetColor();
        }

        Console.WriteLine("\nНажмите Enter, чтобы вернуться в главное меню...");
        Console.ReadLine();
    }

    private static List<LicenseHistoryItem> LoadHistory()
    {
        if (!File.Exists(HistoryFile))
            return new List<LicenseHistoryItem>();

        try
        {
            var json = File.ReadAllText(HistoryFile, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<LicenseHistoryItem>>(json, JsonOptions) ?? new List<LicenseHistoryItem>();
        }
        catch
        {
            return new List<LicenseHistoryItem>();
        }
    }

    private static void SaveToHistory(LicenseHistoryItem item)
    {
        try
        {
            if (!Directory.Exists(StorageFolder))
                Directory.CreateDirectory(StorageFolder);

            var history = LoadHistory();
            history.Add(item);
            var json = JsonSerializer.Serialize(history, JsonOptions);
            File.WriteAllText(HistoryFile, json, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[ПРЕДУПРЕЖДЕНИЕ] Не удалось сохранить историю: {ex.Message}");
            Console.ResetColor();
        }
    }

    private static void EnsureStorageAndKeysGenerated()
    {
        if (!Directory.Exists(StorageFolder))
            Directory.CreateDirectory(StorageFolder);

        // Если ключи лежали в старой папке рядом с exe, переносим их на Рабочий стол
        if (!File.Exists(PrivateKeyFile) && File.Exists("leon_ecdsa_private.key"))
        {
            File.Copy("leon_ecdsa_private.key", PrivateKeyFile, true);
        }
        if (!File.Exists(PublicKeyFile) && File.Exists("ecdsa_public_key.txt"))
        {
            File.Copy("ecdsa_public_key.txt", PublicKeyFile, true);
        }

        if (!File.Exists(PrivateKeyFile) || !File.Exists(PublicKeyFile))
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllBytes(PrivateKeyFile, ecdsa.ExportECPrivateKey());

            var pubParams = ecdsa.ExportParameters(false);
            byte[] pubBytes = new byte[64];
            Buffer.BlockCopy(pubParams.Q.X!, 0, pubBytes, 0, 32);
            Buffer.BlockCopy(pubParams.Q.Y!, 0, pubBytes, 32, 32);

            File.WriteAllText(PublicKeyFile, Convert.ToBase64String(pubBytes));
            Console.WriteLine($"[INFO] Сгенерирована мастер-пара ECDSA P-256 ключей в: {StorageFolder}");
        }
    }

    private static string Base64UrlEncode(byte[] input) =>
        Convert.ToBase64String(input).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public class LicenseHistoryItem
{
    public string IssuedAt { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public string ModuleCode { get; set; } = string.Empty;
    public int Days { get; set; }
    public string ValidTill { get; set; } = string.Empty;
    public string MachineId { get; set; } = "ANY";
    public string Token { get; set; } = string.Empty;
}