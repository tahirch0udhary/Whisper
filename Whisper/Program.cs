using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using Vosk;

class Program
{
    // ═══════════════════════════════════════════════════════
    // AMERICAN ENGLISH MODEL
    // ═══════════════════════════════════════════════════════
    static string modelPath = "vosk-model-en-us-0.22";
    static string modelUrl = "https://alphacephei.com/vosk/models/vosk-model-en-us-0.22.zip";

    static Queue<string> transcriptionQueue = new Queue<string>();
    static object queueLock = new object();

    static int PAUSE_MS = 1500;
    static int SILENCE_THRESHOLD = 50;  // Low for your voice
    static int SYSTEM_SILENCE_THRESHOLD = 300;  // HIGH for system audio to block "the the the"

    static async Task Main(string[] args)
    {
        Console.WriteLine("╔════════════════════════════════════════════════════════╗");
        Console.WriteLine("║   VOSK - AMERICAN ENGLISH MODEL                        ║");
        Console.WriteLine("║   Fixed: No more 'the the the' noise!                  ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════╝\n");

        await DownloadModelIfNeeded();

        Vosk.Vosk.SetLogLevel(-1);
        Console.WriteLine("Loading model...");

        Model model;
        try
        {
            model = new Model(modelPath);
            Console.WriteLine("Model loaded!\n");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error: {ex.Message}");
            return;
        }

        // Show microphones
        Console.WriteLine("Microphones:");
        for (int i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            var caps = WaveInEvent.GetCapabilities(i);
            Console.WriteLine($"   [{i}] {caps.ProductName}");
        }

        Console.Write("\nSelect mic (ENTER=0): ");
        int micIndex = 0;
        var input = Console.ReadLine()?.Trim();
        if (!string.IsNullOrEmpty(input) && int.TryParse(input, out int idx))
            micIndex = idx;

        using var micRecognizer = new VoskRecognizer(model, 16000.0f);
        using var systemRecognizer = new VoskRecognizer(model, 16000.0f);

        // ═══════════════════════════════════════════════════════
        // MICROPHONE - Your Voice
        // ═══════════════════════════════════════════════════════
        var mic = new WaveInEvent
        {
            DeviceNumber = micIndex,
            WaveFormat = new WaveFormat(16000, 1),
            BufferMilliseconds = 50
        };

        string lastPartial = "";
        string accumulatedText = "";
        DateTime lastSoundTime = DateTime.Now;
        bool isSpeaking = false;

        mic.DataAvailable += (s, e) =>
        {
            if (e.BytesRecorded == 0) return;

            double volume = CalculateVolume(e.Buffer, e.BytesRecorded);
            bool hasSound = volume > SILENCE_THRESHOLD;

            if (hasSound)
            {
                lastSoundTime = DateTime.Now;
                isSpeaking = true;

                bool isFinal = micRecognizer.AcceptWaveform(e.Buffer, e.BytesRecorded);

                if (isFinal)
                {
                    string result = micRecognizer.Result();
                    string text = ExtractText(result);

                    if (!string.IsNullOrWhiteSpace(text) && !IsNoise(text))
                    {
                        if (!string.IsNullOrEmpty(accumulatedText))
                            accumulatedText += " ";
                        accumulatedText += text;
                    }
                    lastPartial = "";
                }
                else
                {
                    string partial = micRecognizer.PartialResult();
                    string text = ExtractPartial(partial);

                    if (!string.IsNullOrEmpty(text) && text != lastPartial && !IsNoise(text))
                    {
                        lastPartial = text;

                        string display = accumulatedText;
                        if (!string.IsNullOrEmpty(display) && !string.IsNullOrEmpty(text))
                            display += " ";
                        display += text;

                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.Write($"\r>> {display}                                                                      ");
                        Console.ResetColor();
                    }
                }
            }
            else
            {
                if (isSpeaking)
                {
                    double silenceMs = (DateTime.Now - lastSoundTime).TotalMilliseconds;

                    if (silenceMs > PAUSE_MS)
                    {
                        isSpeaking = false;

                        string finalResult = micRecognizer.FinalResult();
                        string finalText = ExtractText(finalResult);

                        if (!string.IsNullOrWhiteSpace(finalText) && !IsNoise(finalText))
                        {
                            if (!string.IsNullOrEmpty(accumulatedText))
                                accumulatedText += " ";
                            accumulatedText += finalText;
                        }

                        string cleanedFinal = CleanText(accumulatedText);

                        if (!string.IsNullOrWhiteSpace(cleanedFinal))
                        {
                            Console.ForegroundColor = ConsoleColor.Green;
                            Console.WriteLine($"\r[{DateTime.Now:HH:mm:ss}] [YOU] {cleanedFinal}                                                          ");
                            Console.ResetColor();
                            AddToQueue("YOU", cleanedFinal);
                        }

                        accumulatedText = "";
                        lastPartial = "";
                    }
                }
            }
        };

        // ═══════════════════════════════════════════════════════
        // SYSTEM AUDIO - Other Person (HIGH THRESHOLD!)
        // ═══════════════════════════════════════════════════════
        WasapiLoopbackCapture systemAudio = null;
        MediaFoundationResampler resampler = null;
        BufferedWaveProvider systemProvider = null;
        CancellationTokenSource cts = new CancellationTokenSource();
        Task systemTask = null;

        try
        {
            systemAudio = new WasapiLoopbackCapture();

            systemProvider = new BufferedWaveProvider(systemAudio.WaveFormat)
            {
                DiscardOnBufferOverflow = true
            };

            systemAudio.DataAvailable += (s, e) =>
            {
                if (e.BytesRecorded > 0)
                    systemProvider.AddSamples(e.Buffer, 0, e.BytesRecorded);
            };

            resampler = new MediaFoundationResampler(systemProvider, new WaveFormat(16000, 1));

            string sysLastPartial = "";
            string sysAccumulated = "";
            DateTime sysLastSound = DateTime.Now;
            bool sysIsSpeaking = false;

            systemTask = Task.Run(async () =>
            {
                var buffer = new byte[4000];

                while (!cts.Token.IsCancellationRequested)
                {
                    int bytesRead = resampler.Read(buffer, 0, buffer.Length);

                    if (bytesRead > 0)
                    {
                        double volume = CalculateVolume(buffer, bytesRead);

                        // HIGH THRESHOLD for system audio - blocks background noise!
                        bool hasSound = volume > SYSTEM_SILENCE_THRESHOLD;

                        if (hasSound)
                        {
                            sysLastSound = DateTime.Now;
                            sysIsSpeaking = true;

                            bool isFinal = systemRecognizer.AcceptWaveform(buffer, bytesRead);

                            if (isFinal)
                            {
                                string result = systemRecognizer.Result();
                                string text = ExtractText(result);

                                // Extra check for system audio
                                if (!string.IsNullOrWhiteSpace(text) && !IsNoise(text) && !IsRepeatedWord(text))
                                {
                                    if (!string.IsNullOrEmpty(sysAccumulated))
                                        sysAccumulated += " ";
                                    sysAccumulated += text;
                                }
                                sysLastPartial = "";
                            }
                            else
                            {
                                string partial = systemRecognizer.PartialResult();
                                string text = ExtractPartial(partial);

                                // Don't show "the the the" in partial
                                if (!string.IsNullOrEmpty(text) && text != sysLastPartial &&
                                    !IsNoise(text) && !IsRepeatedWord(text))
                                {
                                    sysLastPartial = text;

                                    string display = sysAccumulated;
                                    if (!string.IsNullOrEmpty(display) && !string.IsNullOrEmpty(text))
                                        display += " ";
                                    display += text;

                                    Console.ForegroundColor = ConsoleColor.DarkCyan;
                                    Console.Write($"\r>> [OTHER] {display}                                                            ");
                                    Console.ResetColor();
                                }
                            }
                        }
                        else
                        {
                            if (sysIsSpeaking)
                            {
                                double silenceMs = (DateTime.Now - sysLastSound).TotalMilliseconds;

                                if (silenceMs > PAUSE_MS)
                                {
                                    sysIsSpeaking = false;

                                    string finalResult = systemRecognizer.FinalResult();
                                    string finalText = ExtractText(finalResult);

                                    if (!string.IsNullOrWhiteSpace(finalText) && !IsNoise(finalText) && !IsRepeatedWord(finalText))
                                    {
                                        if (!string.IsNullOrEmpty(sysAccumulated))
                                            sysAccumulated += " ";
                                        sysAccumulated += finalText;
                                    }

                                    string cleanedFinal = CleanText(sysAccumulated);

                                    if (!string.IsNullOrWhiteSpace(cleanedFinal))
                                    {
                                        Console.ForegroundColor = ConsoleColor.Cyan;
                                        Console.WriteLine($"\r[{DateTime.Now:HH:mm:ss}] [OTHER] {cleanedFinal}                                                        ");
                                        Console.ResetColor();
                                        AddToQueue("OTHER", cleanedFinal);
                                    }

                                    sysAccumulated = "";
                                    sysLastPartial = "";
                                }
                            }
                        }
                    }

                    await Task.Delay(10);
                }
            });

            Console.WriteLine("System audio ready!");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"System audio error: {ex.Message}");
        }

        // ═══════════════════════════════════════════════════════
        // START
        // ═══════════════════════════════════════════════════════
        Console.WriteLine("\n═══════════════════════════════════════════════════════");
        Console.WriteLine("  🇺🇸 AMERICAN ENGLISH TRANSCRIPTION");
        Console.WriteLine("═══════════════════════════════════════════════════════");
        Console.WriteLine();
        Console.WriteLine($"  Model: {modelPath}");
        Console.WriteLine($"  Mic threshold: {SILENCE_THRESHOLD}");
        Console.WriteLine($"  System threshold: {SYSTEM_SILENCE_THRESHOLD} (high to block noise)");
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("  >> = Speaking");
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("  [YOU] = Your sentence");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("  [OTHER] = Other person");
        Console.ResetColor();
        Console.WriteLine();
        Console.WriteLine("  Press ENTER to stop...");
        Console.WriteLine();
        Console.WriteLine("═══════════════════════════════════════════════════════\n");

        mic.StartRecording();
        systemAudio?.StartRecording();

        Console.ReadLine();

        mic.StopRecording();
        systemAudio?.StopRecording();
        cts.Cancel();

        mic.Dispose();
        systemAudio?.Dispose();
        resampler?.Dispose();
        model.Dispose();

        Console.WriteLine("\n═══════════════════════════════════════════════════════");
        Console.WriteLine("  CONVERSATION:");
        Console.WriteLine("═══════════════════════════════════════════════════════");
        Console.WriteLine(GetConversation());
    }

    static double CalculateVolume(byte[] buffer, int length)
    {
        double sum = 0;
        for (int i = 0; i < length - 1; i += 2)
        {
            short sample = BitConverter.ToInt16(buffer, i);
            sum += sample * sample;
        }
        return Math.Sqrt(sum / Math.Max(1, length / 2));
    }

    // ═══════════════════════════════════════════════════════
    // CHECK IF TEXT IS REPEATED WORD (like "the the the")
    // ═══════════════════════════════════════════════════════
    static bool IsRepeatedWord(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        var words = text.ToLower().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (words.Length == 0) return true;
        if (words.Length == 1) return false;

        // Check if all words are the same
        string firstWord = words[0];
        bool allSame = true;

        foreach (var word in words)
        {
            if (word != firstWord)
            {
                allSame = false;
                break;
            }
        }

        return allSame;
    }

    static bool IsNoise(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        string lower = text.ToLower().Trim();

        // Single noise words (NO "i" here!)
        string[] noiseWords = {
            "the", "a", "an", "um", "uh", "hmm", "ah", "oh", "huh",
            "mm", "mhm", "hm", "er", "eh", "ha", "haha", "okay", "ok",
            "yes", "no", "yeah"
        };

        foreach (var noise in noiseWords)
        {
            if (lower == noise) return true;
        }

        // Check if it's just "the" repeated
        if (IsRepeatedWord(text)) return true;

        if (lower.Length < 2) return true;

        return false;
    }

    static string CleanText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        text = text.Trim();

        // Remove repeated consecutive words
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cleaned = new List<string>();
        string lastWord = "";

        foreach (var word in words)
        {
            if (!word.Equals(lastWord, StringComparison.OrdinalIgnoreCase))
            {
                cleaned.Add(word);
                lastWord = word;
            }
        }

        // Remove "the" from start only (not "i"!)
        while (cleaned.Count > 0 && cleaned[0].ToLower() == "the")
            cleaned.RemoveAt(0);

        // Remove "the" from end only
        while (cleaned.Count > 0 && cleaned[cleaned.Count - 1].ToLower() == "the")
            cleaned.RemoveAt(cleaned.Count - 1);

        if (cleaned.Count == 0) return "";

        text = string.Join(" ", cleaned);

        if (IsNoise(text)) return "";
        if (text.Length < 2) return "";

        // Capitalize
        text = char.ToUpper(text[0]) + text.Substring(1);

        // Add period
        if (!text.EndsWith(".") && !text.EndsWith("!") && !text.EndsWith("?"))
            text += ".";

        return text;
    }

    static string ExtractText(string json)
    {
        try
        {
            int s = json.IndexOf("\"text\"");
            if (s < 0) return "";
            s = json.IndexOf("\"", s + 6) + 1;
            int e = json.IndexOf("\"", s);
            return e > s ? json.Substring(s, e - s).Trim() : "";
        }
        catch { return ""; }
    }

    static string ExtractPartial(string json)
    {
        try
        {
            int s = json.IndexOf("\"partial\"");
            if (s < 0) return "";
            s = json.IndexOf("\"", s + 9) + 1;
            int e = json.IndexOf("\"", s);
            return e > s ? json.Substring(s, e - s).Trim() : "";
        }
        catch { return ""; }
    }

    static void AddToQueue(string speaker, string text)
    {
        lock (queueLock)
        {
            transcriptionQueue.Enqueue($"[{speaker}] {text}");
            while (transcriptionQueue.Count > 50)
                transcriptionQueue.Dequeue();
        }
    }

    public static string GetConversation()
    {
        lock (queueLock)
        {
            return transcriptionQueue.Count > 0
                ? string.Join("\n", transcriptionQueue)
                : "(No transcription)";
        }
    }

    static async Task DownloadModelIfNeeded()
    {
        if (Directory.Exists(modelPath))
        {
            Console.WriteLine($"✅ Model found: {modelPath}\n");
            return;
        }

        Console.WriteLine($"📥 Downloading: {modelPath} (~1.8 GB)");
        Console.Write("Download now? (Y/N): ");

        if (Console.ReadLine()?.Trim().ToUpper() != "Y")
        {
            Console.WriteLine($"\nManual: {modelUrl}");
            Environment.Exit(0);
        }

        string zip = Path.Combine(Path.GetTempPath(), "vosk-us.zip");

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromHours(2) };
            using var response = await client.GetAsync(modelUrl, HttpCompletionOption.ResponseHeadersRead);
            var total = response.Content.Headers.ContentLength ?? 0;
            long done = 0;

            using (var stream = await response.Content.ReadAsStreamAsync())
            using (var file = new FileStream(zip, FileMode.Create))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await file.WriteAsync(buffer, 0, read);
                    done += read;
                    Console.Write($"\r  {done * 100 / total}%    ");
                }
            }

            Console.WriteLine("\nExtracting...");
            ZipFile.ExtractToDirectory(zip, ".", true);
            File.Delete(zip);
            Console.WriteLine("Done!\n");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\nError: {ex.Message}");
            try { File.Delete(zip); } catch { }
            Environment.Exit(1);
        }
    }
}
