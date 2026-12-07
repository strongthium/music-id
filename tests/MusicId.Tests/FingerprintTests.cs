using Strongthium.MusicId.AcoustId;

namespace Strongthium.MusicId.Tests;

/// <summary>Chromaprint's compressed fingerprints, AcoustID's terms and scores, and lookups, on made-up fingerprints.</summary>
public sealed class FingerprintTests
{
    // Chromaprint's own small examples: the compressed bytes, and the values they hold.
    public static TheoryData<byte[], uint[]> Examples => new()
    {
        { [1, 0, 0, 1, 1], [1] },
        { [1, 0, 0, 1, 73, 0], [7] },
        { [1, 0, 0, 1, 7, 0], [1 << 6] },
        { [1, 0, 0, 1, 7, 2], [1 << 8] },
        { [1, 0, 0, 2, 65, 0], [1, 0] },
        { [1, 0, 0, 2, 1, 0], [1, 1] },
    };

    [Theory]
    [MemberData(nameof(Examples))]
    public void Reads_and_writes_Chromaprints_examples(byte[] compressed, uint[] values)
    {
        Assert.True(Chromaprint.TryDecode(compressed, out var read, out var algorithm, out var problem), problem);
        Assert.Equal(1, algorithm);
        Assert.Equal(values, read);
        Assert.Equal(compressed, Chromaprint.Compress(values));
    }

    [Fact]
    public void Round_trips_any_values()
    {
        var random = new Random(7);
        foreach (var length in new[] { 0, 1, 2, 3, 100, 949, 5000 })
        {
            var values = Song(random, length);
            if (length > 3) values[1] = uint.MaxValue; // every gap of 1, and the top bit
            if (length > 3) values[2] = 0x8000_0001; // a gap of 31, the longest
            var text = Chromaprint.Encode(values);
            Assert.DoesNotContain('=', text);
            Assert.DoesNotContain('+', text);
            Assert.DoesNotContain('/', text);
            Assert.Equal(values, Chromaprint.Decode(text, out var algorithm));
            Assert.Equal(Chromaprint.DefaultAlgorithm, algorithm);
        }
    }

    [Fact]
    public void Reads_the_header_and_either_base64()
    {
        var values = Song(new Random(3), 300);
        var bytes = Chromaprint.Compress(values, algorithm: 2);
        Assert.Equal([2, 0, 1, 44], bytes[..4]);

        var standard = Convert.ToBase64String(bytes); // + and /, with padding
        Assert.Equal(values, Chromaprint.Decode("  " + standard + "\n", out var algorithm));
        Assert.Equal(2, algorithm);
    }

    [Theory]
    [InlineData("")]
    [InlineData("AQ")] // a header cut short
    [InlineData("AQAAAg")] // two values, and no data for them
    [InlineData("AQAAAQ*")] // not base64
    [InlineData("AQAAA")] // a length base64 can't have
    [InlineData("AQ____")] // 16 million values claimed in a few bytes: refused before anything is set aside for them
    public void Refuses_what_isnt_a_fingerprint(string text)
    {
        Assert.False(Chromaprint.TryDecode(text, out _, out _, out var problem));
        Assert.NotEmpty(problem);
        Assert.Throws<FormatException>(() => Chromaprint.Decode(text, out _));
    }

    [Fact]
    public void Refuses_a_fingerprint_whose_long_gaps_are_missing()
    {
        var bytes = Chromaprint.Compress([1u << 20]);
        Assert.False(Chromaprint.TryDecode(bytes.AsSpan(0, bytes.Length - 1), out _, out _, out var problem));
        Assert.Contains("long gaps", problem);
    }

    [Fact]
    public void Terms_start_ten_seconds_in_and_are_distinct_top_bits()
    {
        var values = Enumerable.Range(0, 400).Select(i => (uint)i << 8 | 0xF).ToArray();
        var terms = Matching.ExtractQuery(values);
        Assert.Equal(Matching.QueryLength, terms.Length);
        Assert.Equal((uint)80 << 8, terms[0]);
        Assert.Equal((uint)199 << 8, terms[^1]);

        // Short: starts early enough to give as many as it can.
        var shortOne = values[..150];
        Assert.Equal((uint)30 << 8, Matching.ExtractQuery(shortOne)[0]);
        Assert.Equal(50, Matching.ExtractQuery(values[..50]).Length);

        // Values that differ only in their last 4 bits are one term.
        var close = new uint[] { 0x10, 0x11, 0x1F, 0x20 };
        Assert.Equal([0x10u, 0x20u], Matching.ExtractQuery(close));
    }

    [Fact]
    public void Terms_skip_silence_but_count_it_in_the_start()
    {
        Assert.Empty(Matching.ExtractQuery([Matching.Silence, Matching.Silence]));

        // 200 values, the first 100 silence: 100 aren't silence, so the start is max(0, min(100 - 120, 80)) = 0, and
        // the terms are the 100 after the silence.
        var values = Enumerable.Repeat(Matching.Silence, 100).Concat(Enumerable.Range(1, 100).Select(i => (uint)i << 8)).ToArray();
        var terms = Matching.ExtractQuery(values);
        Assert.Equal(100, terms.Length);
        Assert.Equal((uint)1 << 8, terms[0]);
    }

    [Fact]
    public void A_fingerprint_matches_itself_fully()
    {
        var song = Song(new Random(1), 950);
        Assert.Equal(1f, Matching.Compare(song, song));
        Assert.Equal(1f, Matching.Compare(song, song, maxOffset: 0));
    }

    [Fact]
    public void A_later_start_still_matches()
    {
        var song = Song(new Random(2), 950);
        var later = Noisy(new Random(3), song[24..], bits: 2);

        // 3 s in, with 1.5 bits in 32 changed on average (two flips may cancel): about 1 − 2 × 1.5/32 = 0.91.
        var score = Matching.Compare(song, later);
        Assert.InRange(score, 0.87f, 0.95f);
        Assert.Equal(score, Matching.Compare(later, song), 2);

        // Beyond the allowed offset the alignment is lost.
        var farther = song[100..];
        Assert.True(Matching.Compare(song, farther) < 0.2f);
        Assert.Equal(1f, Matching.Compare(song, farther, maxOffset: 0));
    }

    [Fact]
    public void Unrelated_songs_score_near_nothing()
    {
        var random = new Random(4);
        Assert.True(Matching.Compare(Song(random, 950), Song(random, 950)) < 0.1f);
        Assert.Equal(0f, Matching.Compare([], Song(random, 10)));
        Assert.Equal(0f, Matching.Compare([5u], [5u]));
    }

    [Fact]
    public void A_song_with_few_distinct_values_is_marked_down()
    {
        // A loop of 8 values: alignment works, but a match like this is weak evidence.
        var random = new Random(5);
        var loop = Song(random, 8);
        var drone = Enumerable.Range(0, 400).Select(i => loop[i % 8]).ToArray();
        var copy = Noisy(random, drone, bits: 1);
        var plain = 1 - 2 * (1 / 32f);
        Assert.True(Matching.Compare(drone, copy) < plain * plain);
    }

    [Fact]
    public void A_lookup_finds_the_track_and_keeps_its_best_fingerprint()
    {
        var random = new Random(6);
        var index = new MemoryFingerprintIndex();
        var songs = Enumerable.Range(0, 50).Select(_ => Song(random, 950)).ToList();
        for (var track = 0; track < songs.Count; track++) index.Add(track, length: 118, songs[track]);
        // Track 7 has a second, poorer fingerprint too.
        var poorer = index.Add(7, length: 119, Noisy(random, songs[7], bits: 5));

        var query = Noisy(random, songs[7][8..], bits: 1);
        var matches = FingerprintMatcher.Match(index, query, duration: 117);
        var match = Assert.Single(matches);
        Assert.Equal(7, match.Track);
        Assert.NotEqual(poorer, match.Doc);
        Assert.True(match.Score > 0.9f);
    }

    [Fact]
    public void A_lookup_leaves_out_fingerprints_of_another_length()
    {
        var random = new Random(8);
        var index = new MemoryFingerprintIndex();
        var song = Song(random, 950);
        index.Add(1, length: 118, song);
        index.Add(2, length: 200, Noisy(random, song, bits: 1));

        Assert.Equal([1], FingerprintMatcher.Match(index, song, duration: 125).Select(match => match.Track));
        Assert.Empty(FingerprintMatcher.Match(index, song, duration: 126));
        Assert.Equal([1], FingerprintMatcher.Match(index, song, duration: 140, lengthDifference: 30).Select(match => match.Track));
        // Unknown length: both.
        Assert.Equal([1, 2], FingerprintMatcher.Match(index, song, duration: null).Select(match => match.Track));
    }

    [Fact]
    public void A_lookup_orders_tracks_by_score_and_stops_at_the_limit()
    {
        var random = new Random(9);
        var index = new MemoryFingerprintIndex();
        var song = Song(random, 950);
        for (var track = 0; track < 12; track++) index.Add(track, length: 118, Noisy(random, song, bits: track % 6));

        var matches = FingerprintMatcher.Match(index, song, duration: 118);
        Assert.Equal(FingerprintMatcher.MaxResults, matches.Count);
        Assert.Equal(matches.OrderByDescending(match => match.Score).Select(match => match.Score), matches.Select(match => match.Score));
        Assert.Equal(1f, matches[0].Score);
        Assert.Equal(3, FingerprintMatcher.Match(index, song, duration: 118, limit: 3).Count);
    }

    [Fact]
    public void A_lookup_of_something_unknown_finds_nothing()
    {
        var random = new Random(10);
        var index = new MemoryFingerprintIndex();
        for (var track = 0; track < 20; track++) index.Add(track, length: 118, Song(random, 950));
        Assert.Empty(FingerprintMatcher.Match(index, Song(random, 950), duration: 118));
        Assert.Empty(FingerprintMatcher.Match(index, [Matching.Silence], duration: 118));
        Assert.Empty(FingerprintMatcher.Match(new MemoryFingerprintIndex(), Song(random, 950), duration: 118));
    }

    [Fact]
    public void A_fingerprint_from_text_is_found()
    {
        var random = new Random(11);
        var index = new MemoryFingerprintIndex();
        var song = Song(random, 950);
        index.Add(42, length: 118, song);
        var query = Chromaprint.Decode(Chromaprint.Encode(Noisy(random, song[16..], bits: 1)), out _);
        Assert.Equal(42, Assert.Single(FingerprintMatcher.Match(index, query, duration: 116)).Track);
    }

    [Fact]
    public void A_candidate_needs_more_than_a_tenth_of_the_top_count()
    {
        // The query shares all 120 of its terms with itself, exactly 12 (a tenth) with one copy and 13 with another.
        // Each copy differs only in bit 4 of the values it changes, so it would score well if it were a candidate.
        var song = Song(new Random(12), 950);
        var terms = Matching.ExtractQuery(song);
        Assert.Equal(Matching.QueryLength, terms.Length);
        uint[] Sharing(int kept) => song.Select((value, i) => i >= Matching.QueryStart + kept && i < Matching.QueryStart + Matching.QueryLength ? value ^ 0x10 : value).ToArray();

        var index = new MemoryFingerprintIndex();
        index.Add(1, length: 118, song);
        index.Add(2, length: 118, Sharing(12));
        index.Add(3, length: 118, Sharing(13));
        var hits = new Dictionary<int, int>();
        index.CountHits(terms, hits);
        Assert.Equal([120, 12, 13], hits.OrderBy(pair => pair.Key).Select(pair => pair.Value));
        Assert.True(Matching.Compare(Sharing(12), song) > 0.9f);

        Assert.Equal([1, 3], FingerprintMatcher.Match(index, song, duration: 118).Select(match => match.Track));
    }

    [Fact]
    public void Equal_counts_and_equal_scores_go_by_AcoustIDs_fingerprint_id()
    {
        // 25 identical fingerprints on 25 tracks, added in the opposite order to their fingerprint ids: the 20 candidates
        // are the lowest ids, and the 10 answers the lowest of those, lowest first.
        var song = Song(new Random(13), 950);
        var index = new MemoryFingerprintIndex();
        for (var track = 0; track < 25; track++) index.Add(track, length: 118, song, fingerprintId: 1000 - track);

        var matches = FingerprintMatcher.Match(index, song, duration: 118);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => 976 + i), matches.Select(match => match.FingerprintId));
        Assert.Equal(Enumerable.Range(0, 10).Select(i => 24 - i), matches.Select(match => match.Track));
        Assert.All(matches, match => Assert.Equal(1f, match.Score));
    }

    [Fact]
    public void The_length_is_checked_after_the_candidates_are_chosen()
    {
        // The 20 lowest fingerprint ids are of the wrong length, so the candidates are all left out, and the 5 of the
        // right length never become candidates: as at AcoustID, nothing is found.
        var song = Song(new Random(14), 950);
        var index = new MemoryFingerprintIndex();
        for (var track = 0; track < 25; track++) index.Add(track, length: track < 20 ? 300 : 118, song, fingerprintId: track + 1);

        Assert.Empty(FingerprintMatcher.Match(index, song, duration: 118));
        Assert.Equal(10, FingerprintMatcher.Match(index, song, duration: 300).Count);
        Assert.Equal(10, FingerprintMatcher.Match(index, song, duration: null).Count);
    }

    [Fact]
    public void A_lookup_keeps_the_limit_and_the_length_window_within_bounds()
    {
        var random = new Random(15);
        var index = new MemoryFingerprintIndex();
        var song = Song(random, 950);
        for (var track = 0; track < 12; track++) index.Add(track, length: 118, song);

        Assert.Equal(FingerprintMatcher.MaxResults, FingerprintMatcher.Match(index, song, duration: 118, limit: 50).Count);
        Assert.Single(FingerprintMatcher.Match(index, song, duration: 118, limit: 0));
        Assert.Empty(FingerprintMatcher.Match(index, song, duration: 158, lengthDifference: 100));   // kept to 30
        Assert.Equal(10, FingerprintMatcher.Match(index, song, duration: 148, lengthDifference: 100).Count);
        Assert.Empty(FingerprintMatcher.Match(index, song, duration: 119, lengthDifference: -5));    // kept to 0
    }

    /// <summary>A made-up song: random values that change gradually, as a real fingerprint's do from one value to
    /// the next.</summary>
    private static uint[] Song(Random random, int length)
    {
        var values = new uint[length];
        var value = (uint)random.NextInt64(0, 1L << 32);
        for (var i = 0; i < length; i++)
        {
            for (var flip = 0; flip < 6; flip++) value ^= 1u << random.Next(32);
            values[i] = value;
        }
        return values;
    }

    /// <summary>A copy with bits flipped in every value, in the last 4, which terms and alignment leave out: so the
    /// index still finds it, and only the score sees the difference.</summary>
    private static uint[] Noisy(Random random, uint[] values, int bits) =>
        values.Select(value =>
        {
            for (var i = 0; i < bits; i++) value ^= 1u << random.Next(0, 4);
            return value;
        }).ToArray();
}
