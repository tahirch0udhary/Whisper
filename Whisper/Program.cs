using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using Vosk;

class Program
{
    // ═══════════════════════════════════════════════════════
    // CONFIGURATION
    // ═══════════════════════════════════════════════════════
    static readonly AppSettings Settings = LoadSettings();

    // Thread-safe objects
    static readonly object ConsoleLock = new object();
    static readonly object QueueLock = new object();

    // Transcription storage
    static readonly Queue<string> TranscriptionQueue = new Queue<string>();

    // Noise detection (HashSet for O(1) lookup)
    static readonly HashSet<string> NoiseWords = new HashSet<string>(
        StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "um", "uh", "hmm", "ah", "oh", "huh",
        "mm", "mhm", "hm", "er", "eh", "ha", "haha", "okay", "ok",
        "yes", "no", "yeah", "so", "like", "and", "but", "or"
    };

    static readonly HashSet<string> RemoveFromEdges = new HashSet<string>(
        StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "and", "so", "but", "or", "like", "um", "uh"
    };

    // Cancellation
    static CancellationTokenSource _cts;
    static bool _isPaused = false;

    static async Task Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        PrintHeader();

        await DownloadModelIfNeeded();

        Vosk.Vosk.SetLogLevel(-1);
        SafeWriteLine("Loading model...", ConsoleColor.White);

        Model model = null;
        WaveInEvent mic = null;
        WasapiLoopbackCapture systemAudio = null;
        MediaFoundationResampler resampler = null;
        VoskRecognizer micRecognizer = null;
        VoskRecognizer systemRecognizer = null;

        _cts = new CancellationTokenSource();

        try
        {
            // Load Vosk model
            model = new Model(Settings.ModelPath);
            SafeWriteLine("Model loaded!\n", ConsoleColor.Green);

            // Show available microphones
            int micIndex = SelectMicrophone();

            // Create recognizers
            micRecognizer = new VoskRecognizer(model, 16000.0f);
            systemRecognizer = new VoskRecognizer(model, 16000.0f);

            // ═══════════════════════════════════════════════════════
            // MICROPHONE SETUP
            // ═══════════════════════════════════════════════════════
            mic = new WaveInEvent
            {
                DeviceNumber = micIndex,
                WaveFormat = new WaveFormat(16000, 1),
                BufferMilliseconds = Settings.BufferMs
            };

            var micProcessor = new AudioProcessor(
                micRecognizer,
                "YOU",
                Settings.MicSilenceThreshold,
                Settings.PauseMs,
                Settings.MaxSpeakingMs,
                ConsoleColor.Yellow,
                ConsoleColor.Green,
                Settings.DebugMode
            );

            mic.DataAvailable += (s, e) =>
            {
                if (_isPaused || e.BytesRecorded == 0) return;
                micProcessor.ProcessAudio(e.Buffer, e.BytesRecorded);
            };

            // ═══════════════════════════════════════════════════════
            // SYSTEM AUDIO SETUP
            // ═══════════════════════════════════════════════════════
            AudioProcessor systemProcessor = null;
            BufferedWaveProvider systemProvider = null;
            Task systemTask = null;

            try
            {
                systemAudio = InitializeSystemAudio();

                if (systemAudio != null)
                {
                    systemProvider = new BufferedWaveProvider(systemAudio.WaveFormat)
                    {
                        DiscardOnBufferOverflow = true
                    };

                    systemAudio.DataAvailable += (s, e) =>
                    {
                        if (e.BytesRecorded > 0)
                            systemProvider.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    };

                    resampler = new MediaFoundationResampler(
                        systemProvider,
                        new WaveFormat(16000, 1)
                    );

                    systemProcessor = new AudioProcessor(
                        systemRecognizer,
                        "OTHER",
                        Settings.SystemSilenceThreshold,
                        Settings.PauseMs,
                        Settings.MaxSpeakingMs,
                        ConsoleColor.DarkCyan,
                        ConsoleColor.Cyan,
                        Settings.DebugMode
                    );

                    systemTask = Task.Run(async () =>
                    {
                        var buffer = new byte[Settings.SystemBufferSize];

                        while (!_cts.Token.IsCancellationRequested)
                        {
                            if (!_isPaused)
                            {
                                int bytesRead = resampler.Read(buffer, 0, buffer.Length);
                                if (bytesRead > 0)
                                {
                                    systemProcessor.ProcessAudio(buffer, bytesRead);
                                }
                            }
                            await Task.Delay(Settings.SystemLoopDelayMs);
                        }
                    }, _cts.Token);

                    SafeWriteLine("System audio ready!", ConsoleColor.Green);
                }
            }
            catch (Exception ex)
            {
                LogError("System audio initialization failed", ex);
            }

            // ═══════════════════════════════════════════════════════
            // START RECORDING
            // ═══════════════════════════════════════════════════════
            PrintInstructions();

            mic.StartRecording();
            systemAudio?.StartRecording();

            // Keyboard handling task
            var keyboardTask = HandleKeyboardAsync();

            // Wait for cancellation
            try
            {
                await Task.Delay(Timeout.Infinite, _cts.Token);
            }
            catch (TaskCanceledException)
            {
                // Normal exit
            }

            // Wait for tasks to complete
            if (systemTask != null)
            {
                try
                {
                    await systemTask;
                }
                catch (TaskCanceledException)
                {
                    // Expected
                }
            }
        }
        catch (Exception ex)
        {
            LogError("Fatal error", ex);
        }
        finally
        {
            // ═══════════════════════════════════════════════════════
            // CLEANUP (Always runs!)
            // ═══════════════════════════════════════════════════════
            SafeWriteLine("\nShutting down...", ConsoleColor.Yellow);

            mic?.StopRecording();
            systemAudio?.StopRecording();

            mic?.Dispose();
            systemAudio?.Dispose();
            resampler?.Dispose();
            micRecognizer?.Dispose();
            systemRecognizer?.Dispose();
            model?.Dispose();
            _cts?.Dispose();

            // Save transcript
            if (Settings.SaveTranscript)
            {
                await SaveFullTranscriptAsync();
            }

            PrintConversation();
        }
    }

    // ═══════════════════════════════════════════════════════
    // AUDIO PROCESSOR CLASS (Fixed delay issues)
    // ═══════════════════════════════════════════════════════
    class AudioProcessor
    {
        private readonly VoskRecognizer _recognizer;
        private readonly string _speakerName;
        private readonly int _silenceThreshold;
        private readonly int _pauseMs;
        private readonly int _maxSpeakingMs;
        private readonly ConsoleColor _partialColor;
        private readonly ConsoleColor _finalColor;
        private readonly bool _debugMode;

        private string _lastPartial = "";
        private string _accumulatedText = "";
        private DateTime _lastSoundTime = DateTime.Now;
        private DateTime _speakingStartTime = DateTime.Now;
        private bool _isSpeaking = false;
        private int _consecutiveSilentFrames = 0;

        // Constants
        private const int SILENT_FRAMES_THRESHOLD = 3;

        public AudioProcessor(
            VoskRecognizer recognizer,
            string speakerName,
            int silenceThreshold,
            int pauseMs,
            int maxSpeakingMs,
            ConsoleColor partialColor,
            ConsoleColor finalColor,
            bool debugMode = false)
        {
            _recognizer = recognizer;
            _speakerName = speakerName;
            _silenceThreshold = silenceThreshold;
            _pauseMs = pauseMs;
            _maxSpeakingMs = maxSpeakingMs;
            _partialColor = partialColor;
            _finalColor = finalColor;
            _debugMode = debugMode;
        }

        public void ProcessAudio(byte[] buffer, int bytesRecorded)
        {
            double volume = CalculateVolume(buffer, bytesRecorded);
            bool hasSound = volume > _silenceThreshold;

            // Debug: Show status in window title
            if (_debugMode)
            {
                double silenceTime = (DateTime.Now - _lastSoundTime).TotalMilliseconds;
                Console.Title = $"[{_speakerName}] Vol: {volume:F0} | Thresh: {_silenceThreshold} | Speaking: {_isSpeaking} | Silence: {silenceTime:F0}ms | Frames: {_consecutiveSilentFrames}";
            }

            // ═══════════════════════════════════════════════════════
            // FORCE CHECK: Finalize if speaking too long or silent too long
            // ═══════════════════════════════════════════════════════
            if (_isSpeaking)
            {
                double silenceMs = (DateTime.Now - _lastSoundTime).TotalMilliseconds;
                double totalSpeakingMs = (DateTime.Now - _speakingStartTime).TotalMilliseconds;

                // Force finalize if:
                // 1. Silent for too long (pauseMs)
                // 2. Speaking for too long (maxSpeakingMs) - safety cap
                // 3. Multiple consecutive silent frames
                if (silenceMs > _pauseMs ||
                    totalSpeakingMs > _maxSpeakingMs ||
                    _consecutiveSilentFrames > SILENT_FRAMES_THRESHOLD)
                {
                    FinalizeCurrentSentence();
                    return;
                }
            }

            // ═══════════════════════════════════════════════════════
            // SOUND DETECTED
            // ═══════════════════════════════════════════════════════
            if (hasSound)
            {
                _consecutiveSilentFrames = 0;  // Reset silent frame counter
                _lastSoundTime = DateTime.Now;

                // Just started speaking
                if (!_isSpeaking)
                {
                    _isSpeaking = true;
                    _speakingStartTime = DateTime.Now;
                }

                bool isFinal = _recognizer.AcceptWaveform(buffer, bytesRecorded);

                if (isFinal)
                {
                    string result = _recognizer.Result();
                    string text = ExtractText(result);

                    if (IsValidText(text))
                    {
                        if (!string.IsNullOrEmpty(_accumulatedText))
                            _accumulatedText += " ";
                        _accumulatedText += text;
                    }
                    _lastPartial = "";
                }
                else
                {
                    string partial = _recognizer.PartialResult();
                    string text = ExtractPartial(partial);

                    if (!string.IsNullOrEmpty(text) && text != _lastPartial && IsValidText(text))
                    {
                        _lastPartial = text;

                        string display = _accumulatedText;
                        if (!string.IsNullOrEmpty(display) && !string.IsNullOrEmpty(text))
                            display += " ";
                        display += text;

                        // Fast partial output (no lock)
                        string prefix = _speakerName == "YOU" ? ">>" : $">> [{_speakerName}]";
                        Console.ForegroundColor = _partialColor;
                        Console.Write($"\r{prefix} {display.PadRight(70)}");
                        Console.ResetColor();
                    }
                }
            }
            // ═══════════════════════════════════════════════════════
            // SILENCE DETECTED
            // ═══════════════════════════════════════════════════════
            else
            {
                _consecutiveSilentFrames++;  // Count silent frames

                // Still need to feed audio to Vosk even during silence
                // This helps it finalize pending words
                if (_isSpeaking)
                {
                    _recognizer.AcceptWaveform(buffer, bytesRecorded);
                }
            }
        }

        private void FinalizeCurrentSentence()
        {
            if (!_isSpeaking) return;

            _isSpeaking = false;
            _consecutiveSilentFrames = 0;

            // Get any remaining text from Vosk
            string finalResult = _recognizer.FinalResult();
            string finalText = ExtractText(finalResult);

            if (IsValidText(finalText))
            {
                if (!string.IsNullOrEmpty(_accumulatedText))
                    _accumulatedText += " ";
                _accumulatedText += finalText;
            }

            string cleanedFinal = CleanText(_accumulatedText);

            if (!string.IsNullOrWhiteSpace(cleanedFinal))
            {
                // Thread-safe final output
                SafeWriteLine(
                    $"\r[{DateTime.Now:HH:mm:ss}] [{_speakerName}] {cleanedFinal.PadRight(60)}",
                    _finalColor
                );
                AddToQueue(_speakerName, cleanedFinal);
            }

            // Reset for next sentence
            _accumulatedText = "";
            _lastPartial = "";
        }

        private bool IsValidText(string text)
        {
            return !string.IsNullOrWhiteSpace(text) &&
                   !IsNoise(text) &&
                   !IsRepeatedWord(text);
        }
    }

    // ═══════════════════════════════════════════════════════
    // THREAD-SAFE CONSOLE METHODS
    // ═══════════════════════════════════════════════════════
    static void SafeWrite(string text, ConsoleColor color)
    {
        lock (ConsoleLock)
        {
            Console.ForegroundColor = color;
            Console.Write(text);
            Console.ResetColor();
        }
    }

    static void SafeWriteLine(string text, ConsoleColor color)
    {
        lock (ConsoleLock)
        {
            Console.ForegroundColor = color;
            Console.WriteLine(text);
            Console.ResetColor();
        }
    }

    // ═══════════════════════════════════════════════════════
    // VOLUME CALCULATION (Optimized)
    // ═══════════════════════════════════════════════════════
    static double CalculateVolume(byte[] buffer, int length)
    {
        if (length < 2) return 0;

        double sum = 0;
        int sampleCount = length / 2;

        for (int i = 0; i < length - 1; i += 2)
        {
            short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
            sum += sample * sample;
        }

        return Math.Sqrt(sum / sampleCount);
    }

    // ═══════════════════════════════════════════════════════
    // TEXT VALIDATION
    // ═══════════════════════════════════════════════════════
    static bool IsRepeatedWord(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        var words = text.ToLower().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (words.Length <= 1) return false;

        string firstWord = words[0];
        return words.All(w => w == firstWord);
    }

    static bool IsNoise(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        string trimmed = text.Trim();

        if (trimmed.Length < 2) return true;
        if (NoiseWords.Contains(trimmed)) return true;

        return false;
    }

    static string CleanText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

        // 1. Remove consecutive duplicates
        for (int i = words.Count - 1; i > 0; i--)
        {
            if (words[i].Equals(words[i - 1], StringComparison.OrdinalIgnoreCase))
                words.RemoveAt(i);
        }

        // 2. Remove filler words from start
        while (words.Count > 0 && RemoveFromEdges.Contains(words[0]))
            words.RemoveAt(0);

        // 3. Remove filler words from end
        while (words.Count > 0 && RemoveFromEdges.Contains(words[^1]))
            words.RemoveAt(words.Count - 1);

        if (words.Count == 0) return "";

        // 4. Join words
        text = string.Join(" ", words);

        if (IsNoise(text) || text.Length < 2) return "";

        // 5. Capitalize first letter
        text = char.ToUpper(text[0]) + text.Substring(1);

        // 6. Fix standalone "i" -> "I"
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\bi\b", "I");

        // 7. Add punctuation
        if (!text.EndsWith(".") && !text.EndsWith("!") && !text.EndsWith("?"))
            text += ".";

        return text;
    }

    // ═══════════════════════════════════════════════════════
    // JSON PARSING (Using System.Text.Json)
    // ═══════════════════════════════════════════════════════
    static string ExtractText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("text", out var textElement))
                return textElement.GetString()?.Trim() ?? "";
            return "";
        }
        catch
        {
            return "";
        }
    }

    static string ExtractPartial(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("partial", out var partialElement))
                return partialElement.GetString()?.Trim() ?? "";
            return "";
        }
        catch
        {
            return "";
        }
    }

    // ═══════════════════════════════════════════════════════
    // QUEUE MANAGEMENT
    // ═══════════════════════════════════════════════════════
    static void AddToQueue(string speaker, string text)
    {
        lock (QueueLock)
        {
            TranscriptionQueue.Enqueue($"[{speaker}] {text}");
            while (TranscriptionQueue.Count > Settings.MaxQueueSize)
                TranscriptionQueue.Dequeue();
        }

        // Auto-save if enabled
        if (Settings.SaveTranscript)
        {
            _ = SaveLineAsync(speaker, text);
        }
    }

    static string GetConversation()
    {
        lock (QueueLock)
        {
            return TranscriptionQueue.Count > 0
                ? string.Join("\n", TranscriptionQueue)
                : "(No transcription)";
        }
    }

    // ═══════════════════════════════════════════════════════
    // FILE SAVING
    // ═══════════════════════════════════════════════════════
    static async Task SaveLineAsync(string speaker, string text)
    {
        try
        {
            Directory.CreateDirectory(Settings.TranscriptPath);
            string filename = Path.Combine(
                Settings.TranscriptPath,
                $"transcript_{DateTime.Now:yyyy-MM-dd}.txt"
            );
            string line = $"[{DateTime.Now:HH:mm:ss}] [{speaker}] {text}\n";
            await File.AppendAllTextAsync(filename, line);
        }
        catch (Exception ex)
        {
            LogError("Failed to save line", ex);
        }
    }

    static async Task SaveFullTranscriptAsync()
    {
        try
        {
            Directory.CreateDirectory(Settings.TranscriptPath);
            string filename = Path.Combine(
                Settings.TranscriptPath,
                $"transcript_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt"
            );

            string content = $"Transcript saved at {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n";
            content += new string('=', 50) + "\n\n";
            content += GetConversation();

            await File.WriteAllTextAsync(filename, content);
            SafeWriteLine($"Transcript saved: {filename}", ConsoleColor.Green);
        }
        catch (Exception ex)
        {
            LogError("Failed to save transcript", ex);
        }
    }

    // ═══════════════════════════════════════════════════════
    // KEYBOARD HANDLING
    // ═══════════════════════════════════════════════════════
    static async Task HandleKeyboardAsync()
    {
        while (!_cts.Token.IsCancellationRequested)
        {
            try
            {
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(true);

                    switch (key.Key)
                    {
                        case ConsoleKey.Spacebar:
                            _isPaused = !_isPaused;
                            SafeWriteLine(
                                $"\n  ** {(_isPaused ? "⏸️  PAUSED" : "▶️  RESUMED")} **\n",
                                ConsoleColor.Magenta
                            );
                            break;

                        case ConsoleKey.S:
                            await SaveFullTranscriptAsync();
                            break;

                        case ConsoleKey.C:
                            lock (QueueLock)
                            {
                                TranscriptionQueue.Clear();
                            }
                            SafeWriteLine("\n  ** Conversation cleared **\n", ConsoleColor.Yellow);
                            break;

                        case ConsoleKey.D:
                            // Toggle debug mode
                            Settings.DebugMode = !Settings.DebugMode;
                            SafeWriteLine(
                                $"\n  ** Debug: {(Settings.DebugMode ? "ON" : "OFF")} **\n",
                                ConsoleColor.Magenta
                            );
                            break;

                        case ConsoleKey.Q:
                        case ConsoleKey.Escape:
                        case ConsoleKey.Enter:
                            _cts.Cancel();
                            break;
                    }
                }

                await Task.Delay(100);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    // ═══════════════════════════════════════════════════════
    // INITIALIZATION HELPERS
    // ═══════════════════════════════════════════════════════
    static int SelectMicrophone()
    {
        SafeWriteLine("Available Microphones:", ConsoleColor.White);

        for (int i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            var caps = WaveInEvent.GetCapabilities(i);
            SafeWriteLine($"   [{i}] {caps.ProductName}", ConsoleColor.Gray);
        }

        SafeWrite("\nSelect microphone (ENTER for default 0): ", ConsoleColor.White);

        int micIndex = 0;
        var input = Console.ReadLine()?.Trim();
        if (!string.IsNullOrEmpty(input) && int.TryParse(input, out int idx))
        {
            if (idx >= 0 && idx < WaveInEvent.DeviceCount)
                micIndex = idx;
        }

        return micIndex;
    }

    static WasapiLoopbackCapture InitializeSystemAudio()
    {
        try
        {
            var capture = new WasapiLoopbackCapture();

            // Quick test
            capture.StartRecording();
            Thread.Sleep(100);
            capture.StopRecording();

            return capture;
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            SafeWriteLine("\n⚠️  System audio capture failed!", ConsoleColor.Red);
            SafeWriteLine("    Possible fixes:", ConsoleColor.Yellow);
            SafeWriteLine("    1. Make sure audio is playing", ConsoleColor.Gray);
            SafeWriteLine("    2. Check default audio output device", ConsoleColor.Gray);
            SafeWriteLine("    3. Run as Administrator", ConsoleColor.Gray);
            SafeWriteLine($"    Error: {ex.Message}\n", ConsoleColor.DarkGray);
            return null;
        }
        catch (Exception ex)
        {
            SafeWriteLine($"\n⚠️  System audio error: {ex.Message}\n", ConsoleColor.Red);
            return null;
        }
    }

    // ═══════════════════════════════════════════════════════
    // LOGGING
    // ═══════════════════════════════════════════════════════
    static void LogError(string message, Exception ex)
    {
        SafeWriteLine($"\n❌ {message}: {ex.Message}", ConsoleColor.Red);

        if (Settings.DebugMode)
        {
            SafeWriteLine($"   Stack: {ex.StackTrace}", ConsoleColor.DarkGray);
        }

        // Save to log file
        try
        {
            Directory.CreateDirectory("logs");
            string logFile = Path.Combine("logs", $"error_{DateTime.Now:yyyy-MM-dd}.log");
            string logEntry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n{ex}\n\n";
            File.AppendAllText(logFile, logEntry);
        }
        catch
        {
            // Ignore logging errors
        }
    }

    // ═══════════════════════════════════════════════════════
    // UI HELPERS
    // ═══════════════════════════════════════════════════════
    static void PrintHeader()
    {
        Console.Clear();
        SafeWriteLine("╔════════════════════════════════════════════════════════╗", ConsoleColor.Cyan);
        SafeWriteLine("║   🎤 VOSK SPEECH TRANSCRIPTION                         ║", ConsoleColor.Cyan);
        SafeWriteLine("║   Real-time voice recognition                          ║", ConsoleColor.Cyan);
        SafeWriteLine("╚════════════════════════════════════════════════════════╝\n", ConsoleColor.Cyan);
    }

    static void PrintInstructions()
    {
        Console.WriteLine();
        SafeWriteLine("═══════════════════════════════════════════════════════", ConsoleColor.DarkGray);
        SafeWriteLine("  🎯 TRANSCRIPTION STARTED", ConsoleColor.White);
        SafeWriteLine("═══════════════════════════════════════════════════════", ConsoleColor.DarkGray);
        Console.WriteLine();
        SafeWriteLine($"  Model: {Settings.ModelPath}", ConsoleColor.Gray);
        SafeWriteLine($"  Mic threshold: {Settings.MicSilenceThreshold}", ConsoleColor.Gray);
        SafeWriteLine($"  System threshold: {Settings.SystemSilenceThreshold}", ConsoleColor.Gray);
        SafeWriteLine($"  Pause detection: {Settings.PauseMs}ms", ConsoleColor.Gray);
        SafeWriteLine($"  Max speaking time: {Settings.MaxSpeakingMs}ms", ConsoleColor.Gray);
        Console.WriteLine();
        SafeWriteLine("  Colors:", ConsoleColor.White);
        SafeWriteLine("    >> Yellow = Speaking (partial)", ConsoleColor.Yellow);
        SafeWriteLine("    [YOU] Green = Your sentence", ConsoleColor.Green);
        SafeWriteLine("    [OTHER] Cyan = Other person", ConsoleColor.Cyan);
        Console.WriteLine();
        SafeWriteLine("  Keyboard shortcuts:", ConsoleColor.White);
        SafeWriteLine("    [SPACE] = Pause/Resume", ConsoleColor.Gray);
        SafeWriteLine("    [S] = Save transcript", ConsoleColor.Gray);
        SafeWriteLine("    [C] = Clear conversation", ConsoleColor.Gray);
        SafeWriteLine("    [D] = Toggle debug mode", ConsoleColor.Gray);
        SafeWriteLine("    [Q/ESC/ENTER] = Quit", ConsoleColor.Gray);
        Console.WriteLine();
        SafeWriteLine("═══════════════════════════════════════════════════════\n", ConsoleColor.DarkGray);
    }

    static void PrintConversation()
    {
        Console.WriteLine();
        SafeWriteLine("═══════════════════════════════════════════════════════", ConsoleColor.DarkGray);
        SafeWriteLine("  CONVERSATION SUMMARY", ConsoleColor.White);
        SafeWriteLine("═══════════════════════════════════════════════════════", ConsoleColor.DarkGray);
        SafeWriteLine(GetConversation(), ConsoleColor.Gray);
        SafeWriteLine("═══════════════════════════════════════════════════════\n", ConsoleColor.DarkGray);
    }

    // ═══════════════════════════════════════════════════════
    // SETTINGS
    // ═══════════════════════════════════════════════════════
    class AppSettings
    {
        public string ModelPath { get; set; } = "vosk-model-en-us-0.22";
        public string ModelUrl { get; set; } = "https://alphacephei.com/vosk/models/vosk-model-en-us-0.22.zip";
        public int PauseMs { get; set; } = 1500;
        public int MaxSpeakingMs { get; set; } = 1000000;
        public int MicSilenceThreshold { get; set; } = 70;
        public int SystemSilenceThreshold { get; set; } = 300;
        public int MaxQueueSize { get; set; } = 50;
        public bool SaveTranscript { get; set; } = true;
        public string TranscriptPath { get; set; } = "transcripts";
        public int BufferMs { get; set; } = 40;
        public int SystemBufferSize { get; set; } = 4000;
        public int SystemLoopDelayMs { get; set; } = 5;
        public bool DebugMode { get; set; } = false;
    }

    static AppSettings LoadSettings()
    {
        const string settingsFile = "appsettings.json";

        try
        {
            if (File.Exists(settingsFile))
            {
                string json = File.ReadAllText(settingsFile);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch
        {
            // Use defaults if loading fails
        }

        // Create default settings file
        var settings = new AppSettings();
        try
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(settingsFile, JsonSerializer.Serialize(settings, options));
        }
        catch
        {
            // Ignore if can't save
        }

        return settings;
    }

    // ═══════════════════════════════════════════════════════
    // MODEL DOWNLOAD
    // ═══════════════════════════════════════════════════════
    static async Task DownloadModelIfNeeded()
    {
        if (Directory.Exists(Settings.ModelPath))
        {
            SafeWriteLine($"✅ Model found: {Settings.ModelPath}\n", ConsoleColor.Green);
            return;
        }

        SafeWriteLine($"📥 Model not found: {Settings.ModelPath}", ConsoleColor.Yellow);
        SafeWriteLine($"   Size: ~1.8 GB", ConsoleColor.Gray);
        SafeWrite("\nDownload now? (Y/N): ", ConsoleColor.White);

        if (Console.ReadLine()?.Trim().ToUpper() != "Y")
        {
            SafeWriteLine($"\nManual download: {Settings.ModelUrl}", ConsoleColor.Cyan);
            Environment.Exit(0);
        }

        string zipPath = Path.Combine(Path.GetTempPath(), "vosk-model.zip");
        DateTime startTime = DateTime.Now;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromHours(2) };

            using var response = await client.GetAsync(
                Settings.ModelUrl,
                HttpCompletionOption.ResponseHeadersRead
            );

            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? 0;
            long downloadedBytes = 0;

            using (var contentStream = await response.Content.ReadAsStreamAsync())
            using (var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                int bytesRead;

                while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await fileStream.WriteAsync(buffer, 0, bytesRead);
                    downloadedBytes += bytesRead;

                    // Progress bar
                    ShowDownloadProgress(downloadedBytes, totalBytes, startTime);
                }
            }

            Console.WriteLine();
            SafeWriteLine("\n📦 Extracting...", ConsoleColor.Yellow);

            ZipFile.ExtractToDirectory(zipPath, ".", true);
            File.Delete(zipPath);

            SafeWriteLine("✅ Done!\n", ConsoleColor.Green);
        }
        catch (Exception ex)
        {
            SafeWriteLine($"\n❌ Download failed: {ex.Message}", ConsoleColor.Red);

            try { File.Delete(zipPath); } catch { }

            SafeWriteLine($"\nManual download: {Settings.ModelUrl}", ConsoleColor.Cyan);
            Environment.Exit(1);
        }
    }

    static void ShowDownloadProgress(long current, long total, DateTime startTime)
    {
        if (total == 0) return;

        int percentage = (int)(current * 100 / total);
        int barWidth = 40;
        int filled = percentage * barWidth / 100;

        double elapsedSeconds = (DateTime.Now - startTime).TotalSeconds;
        double speedMBps = elapsedSeconds > 0 ? (current / elapsedSeconds / 1024 / 1024) : 0;

        double remainingBytes = total - current;
        double etaSeconds = speedMBps > 0 ? (remainingBytes / (speedMBps * 1024 * 1024)) : 0;

        string bar = new string('█', filled) + new string('░', barWidth - filled);
        string currentMB = (current / 1024.0 / 1024.0).ToString("F1");
        string totalMB = (total / 1024.0 / 1024.0).ToString("F1");

        Console.Write($"\r  [{bar}] {percentage}% | {currentMB}/{totalMB} MB | {speedMBps:F1} MB/s | ETA: {etaSeconds:F0}s   ");
    }
}
