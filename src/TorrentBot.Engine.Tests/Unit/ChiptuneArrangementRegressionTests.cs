using TorrentBot.Plugins.Tools.Chiptune;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class ChiptuneArrangementRegressionTests
{
    [Fact]
    public void Recognizable_mode_prefers_counter_melody_over_long_pad()
    {
        var song = new Song(
        [
            new NoteEvent(0, 960, 55, 86, TrackRole.Harmony,
                SourceTrack: 0, SourceChannel: 0, Program: 88),
            new NoteEvent(240, 480, 72, 112, TrackRole.Harmony,
                SourceTrack: 1, SourceChannel: 1, Program: 80)
        ], TempoMap.Fixed(120), new MidiMetadata(
            new Dictionary<int, string> { [0] = "Ambient Pad", [1] = "Counter Melody" },
            [], []));
        var spec = ChiptuneParser.Parse("notes=C4/4 chip=pcspeaker fidelity=recognizable format=wav");

        var hardware = VoiceAllocator.Allocate(song, spec);
        var pad = Assert.Single(hardware.Notes, x => x.Program == 88);
        var melody = Assert.Single(hardware.Notes, x => x.Program == 80);

        Assert.Equal(240, pad.DurationTick);
        Assert.Equal(240, melody.StartTick);
        Assert.Equal(0, hardware.DroppedNotes);
        Assert.True(hardware.RevoicedNotes >= 1);
    }

    [Fact]
    public void Recognizable_mode_does_not_chop_a_long_lead_for_a_same_onset_chord_tone()
    {
        var song = new Song(
        [
            new NoteEvent(0, 960, 72, 118, TrackRole.Lead,
                SourceTrack: 0, SourceChannel: 0, Program: 80),
            new NoteEvent(0, 960, 60, 72, TrackRole.Harmony,
                SourceTrack: 1, SourceChannel: 1, Program: 88),
            new NoteEvent(0, 960, 67, 72, TrackRole.Harmony,
                SourceTrack: 1, SourceChannel: 1, Program: 88),
            new NoteEvent(0, 960, 64, 72, TrackRole.Harmony,
                SourceTrack: 2, SourceChannel: 2, Program: 88)
        ], TempoMap.Fixed(120));
        var spec = ChiptuneParser.Parse("notes=C4/4 chip=gbc fidelity=recognizable format=wav");

        var hardware = VoiceAllocator.Allocate(song, spec);
        var lead = Assert.Single(hardware.Notes, x => x.Program == 80);

        Assert.Equal(960, lead.DurationTick);
        Assert.True(hardware.DroppedNotes >= 1);
        Assert.Equal(0, hardware.ArpeggiatedNotes);
    }

    [Fact]
    public void Auto_arrangement_keeps_strings_as_support_when_a_real_counter_melody_exists()
    {
        var song = new Song(
        [
            new NoteEvent(0, 480, 76, 112, TrackRole.Lead,
                SourceTrack: 0, SourceChannel: 0, Program: 80),
            new NoteEvent(0, 480, 40, 104, TrackRole.Bass,
                SourceTrack: 1, SourceChannel: 1, Program: 32),
            new NoteEvent(0, 480, 67, 96, TrackRole.Harmony,
                SourceTrack: 2, SourceChannel: 2, Program: 48),
            new NoteEvent(0, 480, 72, 100, TrackRole.Harmony,
                SourceTrack: 3, SourceChannel: 3, Program: 81)
        ], TempoMap.Fixed(120), new MidiMetadata(
            new Dictionary<int, string>
            {
                [0] = "Main Lead", [1] = "Bass", [2] = "Strings Pad", [3] = "Counter Melody"
            }, [], []));
        var spec = ChiptuneParser.Parse("midi_base64=AQ== chip=gbc fidelity=recognizable format=wav");

        var planned = ArrangementPlanner.Plan(song, spec);

        Assert.All(planned.Notes.Where(x => x.SourceTrack == 2), x => Assert.Equal(TrackRole.Harmony, x.Role));
        Assert.All(planned.Notes.Where(x => x.SourceTrack == 3), x => Assert.Equal(TrackRole.CounterLead, x.Role));

        var hardware = VoiceAllocator.Allocate(planned, spec);
        Assert.Contains(hardware.Notes, x => x.Role == TrackRole.Lead && x.VoiceClass == "pulse");
        Assert.Contains(hardware.Notes, x => x.Role == TrackRole.Bass && x.Voice == 2);
        Assert.Contains(hardware.Notes, x => x.Role == TrackRole.CounterLead && x.VoiceClass == "pulse");
        Assert.DoesNotContain(hardware.Notes, x => x.Role == TrackRole.Harmony && x.Program == 48 && x.Instrument == "counter");
    }

    [Fact]
    public void Auto_rank_prefers_high_capacity_timbre_target_for_dense_multitrack_MIDI()
    {
        var midiStub = new byte[]
        {
            (byte)'M',(byte)'T',(byte)'h',(byte)'d',0,0,0,6,0,0,0,1,1,0xE0,
            (byte)'M',(byte)'T',(byte)'r',(byte)'k',0,0,0,13,
            0,0x90,60,100,0x83,0x60,0x80,60,0,0,0xFF,0x2F,0
        };
        var spec = ChiptuneParser.Parse("midi_base64=" + Convert.ToBase64String(midiStub));
        var notes = Enumerable.Range(0, 8)
            .Select(i => new NoteEvent(0, 960, 48 + i * 3, 100, TrackRole.Harmony,
                SourceTrack: i, SourceChannel: i, Program: 40 + i))
            .ToArray();
        var song = new Song(notes, TempoMap.Fixed(120));

        var ranking = AutoProfileResolver.Rank(spec, song);

        Assert.NotEmpty(ranking);
        Assert.Equal("snes", ranking[0].Chip);
        Assert.True(ranking[0].Score > ranking.Single(x => x.Chip == "nes").Score);
        Assert.True(ranking[0].Score > ranking.Single(x => x.Chip == "gbc").Score);
    }

    [Fact]
    public void Generated_song_without_explicit_chip_resolves_to_top_ranked_target()
    {
        var spec = ChiptuneParser.Parse("generate=song style=happy key=D scale=major bpm=164 bars=8 seed=42 format=wav");
        var song = ChiptuneParser.Compose(spec);

        var ranking = AutoProfileResolver.Rank(spec, song);
        var resolved = AutoProfileResolver.Resolve(spec, song);

        Assert.False(spec.ChipExplicit);
        Assert.NotEmpty(ranking);
        Assert.Equal(ranking[0].Chip, resolved.Chip);
        Assert.Contains(resolved.Chip, new[] { "snes", "genesis", "pce", "nes", "gbc", "sms", "c64_8580" });
    }

    [Fact]
    public void Explicit_generated_chip_is_never_replaced_by_auto_resolver()
    {
        var spec = ChiptuneParser.Parse("generate=song chip=nes style=happy bars=8 seed=42 format=wav");
        var song = ChiptuneParser.Compose(spec);

        var resolved = AutoProfileResolver.Resolve(spec, song);

        Assert.True(spec.ChipExplicit);
        Assert.Equal("nes", resolved.Chip);
    }
}
