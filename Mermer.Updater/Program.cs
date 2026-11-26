using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace Mermer.Updater
{
    internal class Program
    {
        private static void Main(string[] args)
        {
            Console.Title = "Mermer ERP Updater";
            Console.WriteLine("========================================");
            Console.WriteLine("        Mermer ERP Updater (net48)      ");
            Console.WriteLine("========================================");

            string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "updater.log");

            void Log(string message)
            {
                Console.WriteLine(message);
                try
                {
                    File.AppendAllText(logPath, string.Format("[{0:HH:mm:ss}] {1}{2}", DateTime.Now, message, Environment.NewLine));
                }
                catch { }
            }

            try
            {
                Log(string.Format("Получено аргументов: {0}", args.Length));
                for (int i = 0; i < args.Length; i++)
                {
                    Log(string.Format("  [{0}] = '{1}'", i, args[i]));
                }

                if (args.Length < 4)
                {
                    Log("ОШИБКА: Недостаточно аргументов для обновления.");
                    WaitAndExit();
                    return;
                }

                int targetPid;
                if (!int.TryParse(args[0], out targetPid))
                {
                    Log(string.Format("ОШИБКА: Некорректный PID '{0}'.", args[0]));
                    WaitAndExit();
                    return;
                }

                string zipPath = args[1].Trim('\"');
                string targetDir = args[2].Trim('\"');
                string mainExeName = args[3].Trim('\"');

                // 1. Ожидание завершения основного процесса
                Log(string.Format("[1/4] Ожидание закрытия клиента (PID: {0})...", targetPid));
                try
                {
                    var process = Process.GetProcessById(targetPid);
                    if (!process.WaitForExit(10000))
                    {
                        Log("Процесс не завершился сам, завершаем принудительно...");
                        process.Kill();
                        process.WaitForExit(3000);
                    }
                }
                catch (ArgumentException)
                {
                    Log("Основной процесс уже завершен.");
                }

                // Пауза для освобождения файловых блокировок Windows
                Thread.Sleep(1000);

                // 2. Распаковка архива
                Log(string.Format("[2/4] Распаковка архива: {0}", zipPath));
                if (!File.Exists(zipPath))
                {
                    Log(string.Format("ОШИБКА: Файл архива не найден: {0}", zipPath));
                    WaitAndExit();
                    return;
                }

                using (ZipArchive archive = ZipFile.OpenRead(zipPath))
                {
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name))
                            continue;

                        // Не перезаписываем пользовательские конфигурации
                        if (entry.Name.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase) ||
                            entry.Name.Equals("connectionstrings.json", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string destinationPath = Path.Combine(targetDir, entry.FullName);
                        string dir = Path.GetDirectoryName(destinationPath);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }

                        // Распаковываем поверх с перезаписью
                        entry.ExtractToFile(destinationPath, true);
                    }
                }
                Log("Файлы успешно распакованы.");

                // 3. Удаление временного zip
                Log("[3/4] Удаление временного архива...");
                try
                {
                    if (File.Exists(zipPath))
                        File.Delete(zipPath);
                }
                catch (Exception ex)
                {
                    Log(string.Format("Предупреждение при удалении архива: {0}", ex.Message));
                }

                // 4. Перезапуск клиента
                string mainExePath = Path.Combine(targetDir, mainExeName);
                Log(string.Format("[4/4] Запуск: {0}", mainExePath));

                if (File.Exists(mainExePath))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = mainExePath,
                        WorkingDirectory = targetDir,
                        UseShellExecute = true
                    });
                    Log("Приложение успешно перезапущено.");
                }
                else
                {
                    Log(string.Format("ОШИБКА: Исполняемый файл не найден: {0}", mainExePath));
                    WaitAndExit();
                }
            }
            catch (Exception ex)
            {
                Log(string.Format("КРИТИЧЕСКАЯ ОШИБКА: {0}", ex));
                WaitAndExit();
            }
        }

        private static void WaitAndExit()
        {
            Console.WriteLine();
            Console.WriteLine("Нажмите любую клавишу для закрытия этого окна...");
            Console.ReadKey();
        }
    }
}