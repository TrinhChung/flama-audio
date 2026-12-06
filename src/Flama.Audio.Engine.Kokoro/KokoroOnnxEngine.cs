using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Flama.G2P;
using Flama.G2P.English;
using Flama.G2P.Chinese;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Flama.Audio.Engine.Kokoro;

/// <summary>
/// Execution engine for Hexgrad Kokoro-82M TTS model using ONNX Runtime CPU.
/// Model specs: 82M parameters, 24kHz audio output.
/// Repo: https://github.com/hexgrad/kokoro / https://hf.co/hexgrad/Kokoro-82M
/// </summary>
public class KokoroOnnxEngine : IDisposable
{
    private readonly string _modelPath;
    private readonly string _voicesPath;
    private readonly string _configPath;
    private readonly string _cmuDictPath;

    private InferenceSession? _session;
    private EnglishG2P? _g2p;
    private EnglishG2P? _g2pGb;
    private ChineseG2P? _chineseG2p;
    private ChineseG2P? _chineseG2pGb;
    private KokoroTokenizer? _tokenizer;
    private VoiceManager? _voiceManager;
    private bool _helpersInitialized;

    private readonly object _initLock = new();
    private string _tokenInputName = "tokens";
    private string _styleInputName = "style";
    private string _speedInputName = "speed";
    private int _styleDim = 256;

    public KokoroOnnxEngine(string? baseEngineDir = null)
    {
        string localDataFolder = baseEngineDir
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flama", "Audio", "engines", "kokoro");

        string appDirFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models");

        // Model path resolution
        if (File.Exists(Path.Combine(localDataFolder, "kokoro-v1.0.int8.onnx")))
        {
            _modelPath = Path.Combine(localDataFolder, "kokoro-v1.0.int8.onnx");
        }
        else if (File.Exists(Path.Combine(localDataFolder, "kokoro-v1_0.onnx")))
        {
            _modelPath = Path.Combine(localDataFolder, "kokoro-v1_0.onnx");
        }
        else if (File.Exists(Path.Combine(appDirFolder, "kokoro-v1_0.onnx")))
        {
            _modelPath = Path.Combine(appDirFolder, "kokoro-v1_0.onnx");
        }
        else
        {
            _modelPath = Path.Combine(appDirFolder, "kokoro-v1.0.int8.onnx");
        }

        _voicesPath = ResolveAssetPath(localDataFolder, appDirFolder, "voices-v1.0.bin");
        _configPath = ResolveAssetPath(localDataFolder, appDirFolder, "config.json");
        _cmuDictPath = ResolveAssetPath(localDataFolder, appDirFolder, "cmudict-0.7b.txt");
    }

    private static string ResolveAssetPath(string primaryDir, string fallbackDir, string fileName)
    {
        string primary = Path.Combine(primaryDir, fileName);
        if (File.Exists(primary)) return primary;
        string fallback = Path.Combine(fallbackDir, fileName);
        return File.Exists(fallback) ? fallback : primary;
    }

    public bool IsModelLoaded => _session != null || File.Exists(_modelPath);

    public void Initialize()
    {
        if (_session != null && _helpersInitialized) return;

        lock (_initLock)
        {
            if (!_helpersInitialized)
            {
                var cmuDict = new CmuDictionary(File.Exists(_cmuDictPath) ? _cmuDictPath : null);
                _g2p = new EnglishG2P(cmuDict);
                _g2pGb = new EnglishG2P(cmuDict, british: true);
                Volatile.Write(ref _chineseG2p, new ChineseG2P(_g2p));
                Volatile.Write(ref _chineseG2pGb, new ChineseG2P(_g2pGb));
                _tokenizer = new KokoroTokenizer(File.Exists(_configPath) ? _configPath : null);
                _voiceManager = new VoiceManager(File.Exists(_voicesPath) ? _voicesPath : null);
                _helpersInitialized = true;
            }

            if (_session == null && File.Exists(_modelPath))
            {
                var options = new SessionOptions
                {
                    IntraOpNumThreads = Math.Min(4, Environment.ProcessorCount),
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
                };

                _session = new InferenceSession(_modelPath, options);
                DetectOnnxMetadata(_session);
            }
        }
    }

    public byte[] Synthesize(string text, string voiceId, double speed = 1.0, string? language = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Text cannot be empty", nameof(text));
        }

        Initialize();

        if (_g2p == null || _tokenizer == null || _voiceManager == null)
        {
            throw new InvalidOperationException("Kokoro engine components failed to initialize.");
        }

        if (_session == null)
        {
            throw new FileNotFoundException($"Kokoro ONNX model file not found at '{_modelPath}'. Please install the Kokoro engine.");
        }

        IG2P g2p = ResolveG2P(language, voiceId, text);

        var chunks = SplitIntoChunks(text);
        if (chunks.Count <= 1)
        {
            float[] samples = SynthesizeSingleChunk(chunks.Count == 1 ? chunks[0] : text, voiceId, speed, g2p);
            return PackageWav24kHz(samples);
        }

        var allSamples = new List<float>();
        const int silenceSamples = (int)(24000 * 0.12); // ~120ms natural pause between sentences
        var silence = new float[silenceSamples];

        for (int i = 0; i < chunks.Count; i++)
        {
            float[] chunkSamples = SynthesizeSingleChunk(chunks[i], voiceId, speed, g2p);
            if (chunkSamples.Length > 0)
            {
                allSamples.AddRange(chunkSamples);
                if (i < chunks.Count - 1)
                {
                    allSamples.AddRange(silence);
                }
            }
        }

        return PackageWav24kHz(allSamples.ToArray());
    }

    private float[] SynthesizeSingleChunk(string chunkText, string voiceId, double speed, IG2P g2p)
    {
        // 1. Text -> IPA Phonemes
        string phonemes = g2p.Phonemize(chunkText);
        if (string.IsNullOrWhiteSpace(phonemes))
        {
            return Array.Empty<float>();
        }

        // 2. IPA Phonemes -> Token IDs (split into <=510-token batches if numeric/symbol expansion overflows)
        var tokenBatches = _tokenizer!.TokenizeChunked(phonemes, normalizeAliases: false);
        if (tokenBatches.Count == 0)
        {
            return Array.Empty<float>();
        }

        if (tokenBatches.Count == 1)
        {
            long[] tokenIds = tokenBatches[0];
            if (tokenIds.Length <= 2) return Array.Empty<float>();
            float[] styleVector = _voiceManager!.GetStyleVector(voiceId, tokenIds.Length - 2);
            return RunOnnxInference(tokenIds, styleVector, (float)speed);
        }

        var allSamples = new List<float>();
        var shortPause = new float[(int)(24000 * 0.06)];
        foreach (long[] tokenIds in tokenBatches)
        {
            if (tokenIds.Length <= 2) continue;
            float[] styleVector = _voiceManager!.GetStyleVector(voiceId, tokenIds.Length - 2);
            float[] batchSamples = RunOnnxInference(tokenIds, styleVector, (float)speed);
            if (batchSamples.Length > 0)
            {
                if (allSamples.Count > 0) allSamples.AddRange(shortPause);
                allSamples.AddRange(batchSamples);
            }
        }
        return allSamples.ToArray();
    }

    public static List<string> SplitIntoChunks(string text, int maxChunkChars = 100)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<string>();
        string trimmed = text.Trim();
        if (trimmed.Length <= maxChunkChars) return new List<string> { trimmed };

        // 1. Split on sentence terminators (keeping closing quotes/brackets attached to the sentence),
        //    except after titles, initials and dotted abbreviations.
        string sentencePattern =
            @"(?<=[。！？!?\n][""”'’\)\]\}»》」』]*)(?![。！？!?\n""”'’\)\]\}»》」』])\s*|(?<=\.[""”'’\)\]\}»》」』]*)(?<!\b(?:Mr|Mrs|Ms|Dr|Prof|St|Mt|Jr|Sr|Inc|Ltd|Corp|Ave|Blvd|approx|etc|Gen|Capt|Sgt|vs|No|e\.g|i\.e|[A-Za-z])\.[""”'’\)\]\}»》」』]*)(?!\.)\s+";
        var rawSentences = Regex.Split(trimmed, sentencePattern)
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();

        var chunks = new List<string>();
        foreach (var sentence in rawSentences)
        {
            if (sentence.Length <= maxChunkChars)
            {
                chunks.Add(sentence);
            }
            else
            {
                // Sub-split by clause punctuation: fullwidth ，；： unconditionally, ASCII ,;: only when followed by whitespace
                string clausePattern = @"(?<=[，；：])(?![，；：])\s*|(?<=[,;:])(?=\s)\s*";
                var rawClauses = Regex.Split(sentence, clausePattern)
                    .Select(s => s.Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();

                var currentChunk = new StringBuilder();
                foreach (var clause in rawClauses)
                {
                    int sepLen = 0;
                    if (currentChunk.Length > 0)
                    {
                        char prevLast = currentChunk[^1];
                        char nextFirst = clause[0];
                        if (prevLast is ',' or ';' or ':' || (prevLast < 0x2E80 && nextFirst < 0x2E80))
                        {
                            sepLen = 1;
                        }
                    }

                    if (currentChunk.Length + sepLen + clause.Length <= maxChunkChars)
                    {
                        if (sepLen == 1) currentChunk.Append(' ');
                        currentChunk.Append(clause);
                    }
                    else
                    {
                        if (currentChunk.Length > 0)
                        {
                            chunks.Add(currentChunk.ToString().Trim());
                            currentChunk.Clear();
                        }

                        if (clause.Length <= maxChunkChars)
                        {
                            currentChunk.Append(clause);
                        }
                        else
                        {
                            SplitLongClauseOnBoundaries(clause, maxChunkChars, chunks);
                        }
                    }
                }
                if (currentChunk.Length > 0)
                {
                    chunks.Add(currentChunk.ToString().Trim());
                }
            }
        }

        return chunks.Count > 0 ? chunks : new List<string> { trimmed };
    }

    private static void SplitLongClauseOnBoundaries(string clause, int maxChunkChars, List<string> chunks)
    {
        int pos = 0;
        while (pos < clause.Length)
        {
            if (clause.Length - pos <= maxChunkChars)
            {
                string tail = clause[pos..].Trim();
                if (!string.IsNullOrEmpty(tail)) chunks.Add(tail);
                break;
            }

            int limit = pos + maxChunkChars;
            int splitAt = clause.LastIndexOf(' ', limit - 1, maxChunkChars);
            if (splitAt <= pos)
            {
                splitAt = limit;
                if (char.IsHighSurrogate(clause[splitAt - 1]))
                {
                    splitAt--;
                }
            }

            string piece = clause[pos..splitAt].Trim();
            if (!string.IsNullOrEmpty(piece))
            {
                chunks.Add(piece);
            }

            pos = splitAt;
            while (pos < clause.Length && clause[pos] == ' ') pos++;
        }
    }

    public IG2P ResolveG2P(string? language, string? voiceId, string? text = null)
    {
        if (!_helpersInitialized)
        {
            Initialize();
        }

        string lang = language?.Trim().Replace('_', '-') ?? string.Empty;
        if (!string.IsNullOrEmpty(lang))
        {
            string primarySubtag = lang.Split('-')[0].ToLowerInvariant();
            if (primarySubtag is not ("en" or "zh" or "cmn" or "auto"))
            {
                throw new NotSupportedException($"Language '{language}' is not supported by Kokoro G2P.");
            }
        }

        bool isBritish = lang.StartsWith("en-GB", StringComparison.OrdinalIgnoreCase) ||
                         lang.StartsWith("en-UK", StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrEmpty(voiceId) && voiceId.StartsWith("b", StringComparison.OrdinalIgnoreCase));

        bool isChinese = lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
                         lang.StartsWith("cmn", StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrEmpty(voiceId) && voiceId.StartsWith("z", StringComparison.OrdinalIgnoreCase)) ||
                         ContainsCjk(text);

        if (isChinese)
        {
            return (isBritish ? Volatile.Read(ref _chineseG2pGb) : Volatile.Read(ref _chineseG2p))!;
        }

        return isBritish ? (_g2pGb ?? _g2p!) : _g2p!;
    }

    private static bool ContainsCjk(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
        {
            if (c == '\u3007' ||
                (c >= '\u3400' && c <= '\u4DBF') ||
                (c >= '\u4E00' && c <= '\u9FFF') ||
                (c >= '\uF900' && c <= '\uFAFF') ||
                (c >= '\uD840' && c <= '\uD869'))
            {
                return true;
            }
        }
        return false;
    }

    public bool IsChineseHighPrecisionMode => Volatile.Read(ref _chineseG2p)?.IsHighPrecisionMode ?? false;

    public void ReloadChineseG2p()
    {
        lock (_initLock)
        {
            if (!_helpersInitialized)
            {
                Initialize();
            }

            var zhUs = new ChineseG2P(_g2p);
            zhUs.InitializeLexicon(forceReload: true);
            var zhGb = new ChineseG2P(_g2pGb);

            Volatile.Write(ref _chineseG2p, zhUs);
            Volatile.Write(ref _chineseG2pGb, zhGb);
        }
    }

    public IReadOnlyList<string> GetAvailableVoiceIds()
    {
        Initialize();
        return _voiceManager?.ListVoiceIds() ?? new List<string> { "af_bella", "af_sarah", "am_adam", "am_michael", "bf_emma", "bm_george" };
    }

    private float[] RunOnnxInference(long[] tokenIds, float[] voiceVector, float speed)
    {
        if (_session == null) throw new InvalidOperationException("ONNX session not initialized.");

        // Input 1: tokens [1, N]
        var tokenTensor = new DenseTensor<long>(tokenIds, new[] { 1, tokenIds.Length });

        // Ensure voiceVector matches expected shape [1, _styleDim]
        float[] matchedStyle = voiceVector;
        if (voiceVector.Length != _styleDim)
        {
            matchedStyle = new float[_styleDim];
            Array.Copy(voiceVector, matchedStyle, Math.Min(voiceVector.Length, _styleDim));
        }
        var styleTensor = new DenseTensor<float>(matchedStyle, new[] { 1, _styleDim });

        // Input 3: speed [1]
        var speedTensor = new DenseTensor<float>(new[] { speed }, new[] { 1 });

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(_tokenInputName, tokenTensor),
            NamedOnnxValue.CreateFromTensor(_styleInputName, styleTensor),
            NamedOnnxValue.CreateFromTensor(_speedInputName, speedTensor)
        };

        using var results = _session.Run(inputs);
        // Use first output tensor — models may name it "audio", a numeric index, etc.
        var audioOutput = results.First().AsTensor<float>();

        return audioOutput.ToArray();
    }

    private void DetectOnnxMetadata(InferenceSession session)
    {
        var inputNames = session.InputMetadata.Keys.ToList();
        
        if (inputNames.Contains("input_ids", StringComparer.OrdinalIgnoreCase))
        {
            _tokenInputName = inputNames.First(n => n.Equals("input_ids", StringComparison.OrdinalIgnoreCase));
        }
        else if (inputNames.Contains("tokens", StringComparer.OrdinalIgnoreCase))
        {
            _tokenInputName = inputNames.First(n => n.Equals("tokens", StringComparison.OrdinalIgnoreCase));
        }

        if (inputNames.Contains("style", StringComparer.OrdinalIgnoreCase))
        {
            _styleInputName = inputNames.First(n => n.Equals("style", StringComparison.OrdinalIgnoreCase));
            var shape = session.InputMetadata[_styleInputName].Dimensions;
            if (shape != null && shape.Length >= 2 && shape[1] > 0)
            {
                _styleDim = shape[1];
            }
        }

        if (inputNames.Contains("speed", StringComparer.OrdinalIgnoreCase))
        {
            _speedInputName = inputNames.First(n => n.Equals("speed", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static byte[] PackageWav24kHz(float[] samples)
    {
        const int sampleRate = 24000;
        const short numChannels = 1;
        const short bitsPerSample = 16;

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        int dataSize = samples.Length * 2;

        // RIFF Header
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataSize);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));

        // fmt Chunk
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write(numChannels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * numChannels * (bitsPerSample / 8));
        writer.Write((short)(numChannels * (bitsPerSample / 8)));
        writer.Write(bitsPerSample);

        // data Chunk
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataSize);

        foreach (float sample in samples)
        {
            float clamped = Math.Clamp(sample, -1.0f, 1.0f);
            short pcm = (short)(clamped * short.MaxValue);
            writer.Write(pcm);
        }

        writer.Flush();
        return ms.ToArray();
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
    }
}
