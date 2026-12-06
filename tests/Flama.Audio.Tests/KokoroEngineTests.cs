using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Flama.Audio.Engine.Kokoro;
using Flama.G2P;
using Flama.G2P.English;
using Flama.G2P.Chinese;
using Flama.Audio.Engine.Kokoro.IO;
using Xunit;

namespace Flama.Audio.Tests;

public class KokoroEngineTests
{
    [Fact]
    public void EnglishG2P_Phonemize_SimpleText_ReturnsIPA()
    {
        var g2p = new EnglishG2P();
        string ipa = g2p.Phonemize("Hello world");

        Assert.NotNull(ipa);
        Assert.NotEmpty(ipa);
        Assert.Contains("h", ipa);
        Assert.Contains("w", ipa);
    }

    [Fact]
    public void KokoroTokenizer_Tokenize_ReturnsPaddedTokenIds()
    {
        var tokenizer = new KokoroTokenizer();
        long[] tokens = tokenizer.Tokenize("həlˈO wˈɜɹld");

        Assert.NotNull(tokens);
        Assert.True(tokens.Length >= 3);
        Assert.Equal(0, tokens[0]); // Start pad token
        Assert.Equal(0, tokens[^1]); // End pad token
    }

    [Fact]
    public void KokoroTokenizer_Tokenize_DiphthongsAndAliases_MapsToSingleKokoroTokens()
    {
        var tokenizer = new KokoroTokenizer();

        // Test that Kokoro diphthong tokens O (31), W (39), I (25), A (24), Y (41) are preserved
        long[] tokensDirect = tokenizer.Tokenize("O W I A Y");
        Assert.Contains(31, tokensDirect);
        Assert.Contains(39, tokensDirect);
        Assert.Contains(25, tokensDirect);
        Assert.Contains(24, tokensDirect);
        Assert.Contains(41, tokensDirect);

        // Test that traditional 2-char aliases (oʊ, aʊ, aɪ, eɪ, ɔɪ) are normalized to the exact same tokens
        long[] tokensAlias = tokenizer.Tokenize("oʊ aʊ aɪ eɪ ɔɪ");
        Assert.Contains(31, tokensAlias);
        Assert.Contains(39, tokensAlias);
        Assert.Contains(25, tokensAlias);
        Assert.Contains(24, tokensAlias);
        Assert.Contains(41, tokensAlias);
    }

    [Fact]
    public void VoiceManager_GetStyleVector_Returns256DimensionArray()
    {
        var voiceManager = new VoiceManager();
        float[] vec = voiceManager.GetStyleVector("af_bella", 15);

        Assert.NotNull(vec);
        Assert.Equal(256, vec.Length);
    }

    [Fact]
    public void NpyReader_ReadNpy_ValidHeader_ParsesSuccessfully()
    {
        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            // Magic \x93NUMPY
            writer.Write(new byte[] { 0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y' });
            writer.Write((byte)1); // Major
            writer.Write((byte)0); // Minor

            string header = "{'descr': '<f4', 'fortran_order': False, 'shape': (2, 4), }";
            while ((header.Length + 10 + 2) % 64 != 0) header += " ";
            header += "\n";

            writer.Write((ushort)header.Length);
            writer.Write(System.Text.Encoding.ASCII.GetBytes(header));

            // Write 8 float32 values (2*4)
            for (int i = 0; i < 8; i++)
            {
                writer.Write((float)i * 0.1f);
            }
            writer.Flush();
        }

        ms.Position = 0;
        var (data, shape) = NpyReader.ReadNpy(ms);

        Assert.Equal(8, data.Length);
        Assert.Equal(new[] { 2, 4 }, shape);
    }

    [Fact]
    public void ChineseG2P_Phonemize_SimpleText_ReturnsMandarinIPA()
    {
        var englishG2p = new EnglishG2P();
        var g2p = new ChineseG2P(englishG2p);
        string ipa = g2p.Phonemize("你好");

        Assert.NotNull(ipa);
        Assert.NotEmpty(ipa);
        Assert.Contains("ni↗", ipa);
        Assert.Contains("xau↓", ipa);
    }

    [Fact]
    public void ChineseG2P_Phonemize_MixedText_DispatchesEnglishCorrectly()
    {
        var englishG2p = new EnglishG2P();
        var g2p = new ChineseG2P(englishG2p);
        string ipa = g2p.Phonemize("你好 test");

        Assert.NotNull(ipa);
        Assert.NotEmpty(ipa);
        Assert.Contains("ni↗", ipa);
        Assert.Contains("tˈɛst", ipa);
    }

    [Fact]
    public void PinyinToIpa_Convert_SimplePinyin_ReturnsIPA()
    {
        string ipa = PinyinToIpa.Convert("zhong1");
        Assert.Equal("ʈʂɔ˥ŋ", ipa);
    }

    [Fact]
    public void ChineseTextNormalizer_NormalizesDatesTimesDecimals()
    {
        Assert.Equal("二零二六年九月六日", ChineseTextNormalizer.Normalize("2026年9月6日"));
        Assert.Equal("三点一四", ChineseTextNormalizer.Normalize("3.14"));
        Assert.Equal("百分之八十五", ChineseTextNormalizer.Normalize("85%"));
        Assert.Equal("十五点半", ChineseTextNormalizer.Normalize("15:30"));
    }

    [Fact]
    public void ChineseToneSandhi_AppliesProperly()
    {
        var sandhi = new ToneSandhi();

        // Potential complement: 得不到 -> de5 bu5 dao4
        var buPinyins = new List<string> { "de5", "bu4", "dao4" };
        sandhi.ApplyBuSandhi("得不到", buPinyins);
        Assert.Equal("bu5", buPinyins[1]);

        // 一 before 4th tone -> yi2 (一个 -> yi2 ge4)
        var yiPinyins = new List<string> { "yi1", "ge4" };
        sandhi.ApplyYiSandhi("一个", yiPinyins);
        Assert.Equal("yi2", yiPinyins[0]);
    }

    [Fact]
    public void ChineseG2P_ExternalLexicon_LoadsSuccessfully()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(tempFile, new[]
            {
                "# Custom test lexicon",
                "有的\tyou3 de5",
                "测试词库: ce4,shi4,ci2,ku4",
                "人工智能: rén gōng zhì néng"
            });

            var tempDir = Path.GetDirectoryName(tempFile)!;
            var targetLexicon = Path.Combine(tempDir, "large_pinyin.txt");
            File.Copy(tempFile, targetLexicon, true);

            var g2p = new ChineseG2P(null, tempDir);
            Assert.True(g2p.IsHighPrecisionMode);
            Assert.True(g2p.LexiconWordCount >= 3);

            string ipa = g2p.Phonemize("有的");
            Assert.NotNull(ipa);
            Assert.NotEmpty(ipa);

            if (File.Exists(targetLexicon)) File.Delete(targetLexicon);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void KokoroTokenizer_PreservesMandarinErAndMisakiPhonemeSequences()
    {
        var tokenizer = new KokoroTokenizer();

        // Mandarin ɚ must map to token 85 (not əɹ = 83, 123)
        long[] erTokens = tokenizer.Tokenize("ɚ↘");
        Assert.Equal(new long[] { 0, 85, 173, 0 }, erTokens);

        // "awing" = ˈɔɪŋ must keep ɔ(76) + ɪ(102) + ŋ(112), not merge ɔɪ -> Y(41)
        long[] awingTokens = tokenizer.Tokenize("ˈɔɪŋ");
        Assert.Equal(new long[] { 0, 156, 76, 102, 112, 0 }, awingTokens);

        // "abbotship" = ˈæbətʃˌɪp must keep t(62) + ʃ(131), not merge tʃ -> ʧ(133)
        long[] abbotTokens = tokenizer.Tokenize("ˈæbətʃˌɪp");
        Assert.Contains(62L, abbotTokens);
        Assert.Contains(131L, abbotTokens);
        Assert.DoesNotContain(133L, abbotTokens);
    }

    [Fact]
    public void KokoroTokenizer_DefaultVocabMatchesConfigAndDropsUnknownChars()
    {
        var defaultTokenizer = new KokoroTokenizer();
        Assert.Equal(114, defaultTokenizer.Vocab.Count);
        Assert.False(defaultTokenizer.Vocab.ContainsKey("g"));
        Assert.False(defaultTokenizer.Vocab.ContainsKey("ɝ"));

        string localConfig = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Flama", "Audio", "engines", "kokoro", "config.json");
        if (File.Exists(localConfig))
        {
            var configTokenizer = new KokoroTokenizer(localConfig);
            Assert.Equal(configTokenizer.Vocab.Count, defaultTokenizer.Vocab.Count);
            foreach (var (k, v) in configTokenizer.Vocab)
            {
                Assert.True(defaultTokenizer.Vocab.TryGetValue(k, out int defVal) && defVal == v, $"Vocab mismatch on '{k}'");
            }
        }

        // Unknown symbols must be dropped rather than turned into spurious space token 16
        long[] unknownTokens = defaultTokenizer.Tokenize("a~b", normalizeAliases: false);
        Assert.Equal(new long[] { 0, 43, 44, 0 }, unknownTokens);
    }

    [Fact]
    public void KokoroTokenizer_TokenizeChunked_SplitsOver510TokensLosslessly()
    {
        var tokenizer = new KokoroTokenizer();
        string longPhonemes = string.Join(", ", Enumerable.Repeat("həlˈO wˈɜɹld", 100));

        var batches = tokenizer.TokenizeChunked(longPhonemes, normalizeAliases: false);
        Assert.True(batches.Count >= 2);
        foreach (var batch in batches)
        {
            Assert.InRange(batch.Length, 3, 510);
            Assert.Equal(0L, batch[0]);
            Assert.Equal(0L, batch[^1]);
        }
    }

    [Fact]
    public async Task KokoroEngineAdapter_ListVoicesAsync_ExcludesUnsupportedLanguages()
    {
        var adapter = new KokoroEngineAdapter();
        var voices = await adapter.ListVoicesAsync();

        Assert.NotEmpty(voices);
        Assert.Contains(voices, v => v.VoiceId.StartsWith("a", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(voices, v => v.VoiceId.StartsWith("b", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(voices, v => v.VoiceId.StartsWith("z", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(voices, v => "efhijp".Contains(char.ToLowerInvariant(v.VoiceId[0])));
    }

    [Fact]
    public void KokoroOnnxEngine_ResolveG2P_HandlesChineseVariantsMixedTextAndUnsupportedLocales()
    {
        using var engine = new KokoroOnnxEngine();

        Assert.IsType<ChineseG2P>(engine.ResolveG2P("zh", "af_bella"));
        Assert.IsType<ChineseG2P>(engine.ResolveG2P("zh-TW", "af_bella"));
        Assert.IsType<ChineseG2P>(engine.ResolveG2P("zh-Hant", "af_bella"));
        Assert.IsType<ChineseG2P>(engine.ResolveG2P("zh_CN", "af_bella"));
        Assert.IsType<ChineseG2P>(engine.ResolveG2P("en-US", "af_bella", "Hello 你好"));

        var gbG2p = Assert.IsType<EnglishG2P>(engine.ResolveG2P("en-GB", "af_bella"));
        Assert.True(gbG2p.British);

        Assert.Throws<NotSupportedException>(() => engine.ResolveG2P("hi-IN", "af_bella"));
        Assert.Throws<NotSupportedException>(() => engine.ResolveG2P("es-ES", "af_bella"));
    }

    [Fact]
    public void KokoroOnnxEngine_SplitIntoChunks_PreservesNumbersTimesSpacesQuotesAndWordBoundaries()
    {
        string timeAndComma = "At 15:30, the count reached 1,234,567, which was far higher than expected before lunch ended, and then everyone cheered loudly.";
        var chunks = KokoroOnnxEngine.SplitIntoChunks(timeAndComma, maxChunkChars: 100);
        Assert.Contains(chunks, c => c.Contains("15:30, the"));
        Assert.Contains(chunks, c => c.Contains("1,234,567,"));

        string quoted = "\"Hello!\" She said. Wait for Mr. Smith at the corner before we leave the building together.";
        var quoteChunks = KokoroOnnxEngine.SplitIntoChunks(quoted, maxChunkChars: 50);
        Assert.Equal("\"Hello!\"", quoteChunks[0]);
        Assert.StartsWith("She said.", quoteChunks[1]);

        string longClause = string.Join(" ", Enumerable.Repeat("wonderful", 15));
        var wordChunks = KokoroOnnxEngine.SplitIntoChunks(longClause, maxChunkChars: 50);
        Assert.True(wordChunks.Count >= 3);
        foreach (string piece in wordChunks)
        {
            Assert.True(piece.Length <= 50);
            Assert.DoesNotContain("wonderfu ", piece);
            Assert.All(piece.Split(' ', StringSplitOptions.RemoveEmptyEntries), w => Assert.Equal("wonderful", w));
        }
    }

    [Fact]
    public async Task KokoroOnnxEngine_ReloadChineseG2p_IsThreadSafeUnderConcurrentPhonemization()
    {
        using var engine = new KokoroOnnxEngine();
        engine.Initialize();

        var exceptions = new List<Exception>();
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 40; i++)
                {
                    var g2p = engine.ResolveG2P("zh-CN", "zf_xiaobei");
                    string ipa = g2p.Phonemize("今天天气很好，我不要去学校。");
                    Assert.NotEmpty(ipa);
                }
            }
            catch (Exception ex)
            {
                lock (exceptions) exceptions.Add(ex);
            }
        }));

        var reloader = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 5; i++)
                {
                    engine.ReloadChineseG2p();
                }
            }
            catch (Exception ex)
            {
                lock (exceptions) exceptions.Add(ex);
            }
        });

        await Task.WhenAll(readers.Append(reloader));
        Assert.Empty(exceptions);
    }

    [Fact]
    public void EndToEnd_AllPinyinDictionaryEntries_TokenizeCleanlyIntoKokoroVocab()
    {
        var dict = new PinyinDictionary();
        var tokenizer = new KokoroTokenizer();
        var emptyDir = Path.Combine(Path.GetTempPath(), "flama_vocab_check_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyDir);
        try
        {
            var zh = new ChineseG2P(customDataDir: emptyDir);
            int checkedEntries = 0;

            foreach (var (hanzi, _) in dict.AllEntries)
            {
                string ipa = zh.Phonemize(hanzi.ToString());
                Assert.False(string.IsNullOrWhiteSpace(ipa), $"Blank IPA for '{hanzi}'");

                foreach (char ch in ipa)
                {
                    Assert.True(tokenizer.Vocab.ContainsKey(ch.ToString()),
                        $"Character '{ch}' (U+{(int)ch:X4}) in IPA '{ipa}' for Hanzi '{hanzi}' is missing from Kokoro vocab.");
                }
                checkedEntries++;
            }

            Assert.True(checkedEntries > 20000);
        }
        finally
        {
            Directory.Delete(emptyDir, true);
        }
    }
}
