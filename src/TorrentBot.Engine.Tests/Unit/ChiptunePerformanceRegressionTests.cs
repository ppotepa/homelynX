using TorrentBot.Plugins.Tools.Chiptune;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class ChiptunePerformanceRegressionTests
{
    [Fact]
    public void Sustain_without_pedal_up_extends_to_track_end()
    {
        var midi = Midi([
            0, 0xB0, 64, 127,
            0, 0x90, 60, 100,
            30, 0x80, 60, 0,
            30, 0xFF, 0x2F, 0
        ]);
        var spec = ChiptuneParser.Parse($"midi_base64={Convert.ToBase64String(midi)}");
        var note = Assert.Single(ChiptuneParser.Compose(spec).Notes);
        Assert.Equal(120L, note.DurationTick);
        Assert.Equal(60L, note.KeyDurationTick);
        Assert.Equal(60L, note.KeyEndTick);
    }

    [Fact]
    public void Pitch_bend_during_sustain_is_preserved_after_key_release()
    {
        var midi = Midi([
            0, 0xB0, 64, 127,
            0, 0x90, 60, 100,
            30, 0x80, 60, 0,
            15, 0xE0, 0, 96,
            15, 0xB0, 64, 0,
            0, 0xFF, 0x2F, 0
        ]);
        var spec = ChiptuneParser.Parse($"midi_base64={Convert.ToBase64String(midi)}");
        var note = Assert.Single(ChiptuneParser.Compose(spec).Notes);
        Assert.Equal(120L, note.DurationTick);
        Assert.Equal(60L, note.KeyDurationTick);
        Assert.Contains(new PitchBendPoint(90, 12288), note.PitchBends!);
    }

    [Fact]
    public void Reset_all_controllers_releases_active_sustain()
    {
        var midi = Midi([
            0, 0xB0, 64, 127,
            0, 0x90, 60, 100,
            30, 0x80, 60, 0,
            15, 0xB0, 121, 0,
            15, 0xFF, 0x2F, 0
        ]);
        var note = Assert.Single(ChiptuneParser.Compose(ChiptuneParser.Parse($"midi_base64={Convert.ToBase64String(midi)}")).Notes);

        Assert.Equal(60L, note.KeyDurationTick);
        Assert.Equal(90L, note.DurationTick);
    }

    [Fact]
    public void All_notes_off_is_key_release_but_still_respects_sustain()
    {
        var midi = Midi([
            0, 0xB0, 64, 127,
            0, 0x90, 60, 100,
            30, 0xB0, 123, 0,
            30, 0xB0, 64, 0,
            30, 0x80, 60, 0,
            0, 0xFF, 0x2F, 0
        ]);
        var note = Assert.Single(ChiptuneParser.Compose(ChiptuneParser.Parse($"midi_base64={Convert.ToBase64String(midi)}")).Notes);

        Assert.Equal(60L, note.KeyDurationTick);
        Assert.Equal(120L, note.DurationTick);
    }

    [Fact]
    public void All_sound_off_ends_note_immediately_even_before_note_off()
    {
        var midi = Midi([
            0, 0x90, 60, 100,
            30, 0xB0, 120, 0,
            30, 0x80, 60, 0,
            0, 0xFF, 0x2F, 0
        ]);
        var note = Assert.Single(ChiptuneParser.Compose(ChiptuneParser.Parse($"midi_base64={Convert.ToBase64String(midi)}")).Notes);

        Assert.Equal(60L, note.KeyDurationTick);
        Assert.Equal(60L, note.DurationTick);
    }

    [Fact]
    public void Polyphonic_aftertouch_only_modulates_its_own_key()
    {
        var midi = Midi([
            0, 0x90, 60, 100,
            0, 0x90, 64, 100,
            30, 0xA0, 60, 80,
            30, 0x80, 60, 0,
            0, 0x80, 64, 0,
            0, 0xFF, 0x2F, 0
        ]);
        var spec = ChiptuneParser.Parse($"midi_base64={Convert.ToBase64String(midi)}");
        var notes = ChiptuneParser.Compose(spec).Notes.OrderBy(x => x.Pitch).ToArray();
        Assert.Equal(2, notes.Length);
        Assert.Contains(notes[0].ControllerChanges!, x => x.Aftertouch == 80);
        Assert.True(notes[1].ControllerChanges?.All(x => x.Aftertouch == 0) != false);
    }

    [Fact]
    public void Polyphonic_source_lanes_keep_hardware_voice_continuity()
    {
        var song = new Song([
            new NoteEvent(0, 480, 60, 100, TrackRole.Harmony, SourceTrack: 0, SourceChannel: 0, Program: 0),
            new NoteEvent(0, 480, 67, 100, TrackRole.Harmony, SourceTrack: 0, SourceChannel: 0, Program: 0),
            new NoteEvent(480, 480, 62, 100, TrackRole.Harmony, SourceTrack: 0, SourceChannel: 0, Program: 0),
            new NoteEvent(480, 480, 69, 100, TrackRole.Harmony, SourceTrack: 0, SourceChannel: 0, Program: 0)
        ], TempoMap.Fixed(120));
        var spec = ChiptuneParser.Parse("notes=C4/4 chip=nes fidelity=recognizable format=wav");
        var notes = VoiceAllocator.Allocate(song, spec).Notes;
        var low = notes.Where(x => x.Pitch is 60 or 62).OrderBy(x => x.StartTick).ToArray();
        var high = notes.Where(x => x.Pitch is 67 or 69).OrderBy(x => x.StartTick).ToArray();
        Assert.Equal(2, low.Length);
        Assert.Equal(2, high.Length);
        Assert.Equal(low[0].Voice, low[1].Voice);
        Assert.Equal(high[0].Voice, high[1].Voice);
        Assert.NotEqual(low[0].Voice, high[0].Voice);
    }

    [Fact]
    public void Fresh_attack_replaces_same_lane_sustain_tail_on_single_voice_chip()
    {
        var song = new Song([
            new NoteEvent(0, 960, 60, 105, TrackRole.Lead,
                SourceTrack: 0, SourceChannel: 0, Program: 0, KeyDurationTick: 480),
            new NoteEvent(480, 480, 62, 105, TrackRole.Lead,
                SourceTrack: 0, SourceChannel: 0, Program: 0, KeyDurationTick: 480)
        ], TempoMap.Fixed(120));
        var spec = ChiptuneParser.Parse("notes=C4/4 chip=pcspeaker fidelity=recognizable format=wav");
        var hardware = VoiceAllocator.Allocate(song, spec);
        var notes = hardware.Notes.OrderBy(x => x.StartTick).ToArray();
        Assert.Equal(2, notes.Length);
        Assert.Equal(480, notes[0].DurationTick);
        Assert.Equal(480, notes[1].StartTick);
        Assert.Equal(0, hardware.DroppedNotes);
    }

    [Fact]
    public void General_MIDI_families_map_to_semantic_chip_patches()
    {
        var song = new Song([
            new NoteEvent(0, 240, 72, 100, TrackRole.Harmony, SourceTrack: 0, SourceChannel: 0, Program: 72),
            new NoteEvent(240, 240, 72, 100, TrackRole.Harmony, SourceTrack: 1, SourceChannel: 1, Program: 104),
            new NoteEvent(480, 240, 72, 100, TrackRole.Harmony, SourceTrack: 2, SourceChannel: 2, Program: 108),
            new NoteEvent(720, 240, 72, 100, TrackRole.Harmony, SourceTrack: 3, SourceChannel: 3, Program: 110)
        ], TempoMap.Fixed(120));
        var spec = ChiptuneParser.Parse("notes=C4/4 chip=snes fidelity=recognizable format=wav");
        var notes = VoiceAllocator.Allocate(song, spec).Notes.OrderBy(x => x.StartTick).ToArray();
        Assert.Equal(["flute", "pluck", "bell", "strings"], notes.Select(x => x.Instrument).ToArray());
    }

    [Fact]
    public void Format_one_multitrack_midi_keeps_parts_through_gbc_arrangement()
    {
        var midi = FormatOneMidi(
            MelodicTrack("Main Lead", 80, 76, 112),
            MelodicTrack("Finger Bass", 32, 40, 104),
            MelodicTrack("Strings Pad", 48, 67, 88),
            MelodicTrack("Counter Melody", 81, 72, 100),
            DrumTrack("Standard Drums", 36, 110));
        var spec = ChiptuneParser.Parse($"midi_base64={Convert.ToBase64String(midi)} chip=gbc format=wav");

        var imported = ChiptuneParser.Compose(spec);
        Assert.Equal(5, imported.Notes.Count);
        Assert.Equal(5, imported.MidiMetadata!.SourceParts!.Count);
        Assert.Equal(TrackRole.Lead, imported.Notes.Single(x => x.SourceTrack == 0).Role);
        Assert.Equal(TrackRole.Bass, imported.Notes.Single(x => x.SourceTrack == 1).Role);
        Assert.Equal(TrackRole.Harmony, imported.Notes.Single(x => x.SourceTrack == 2).Role);
        Assert.Equal(TrackRole.Drums, imported.Notes.Single(x => x.SourceTrack == 4).Role);

        var planned = ArrangementPlanner.Plan(imported, spec);
        Assert.Equal(TrackRole.CounterLead, planned.Notes.Single(x => x.SourceTrack == 3).Role);
        Assert.Equal(TrackRole.Harmony, planned.Notes.Single(x => x.SourceTrack == 2).Role);

        var hardware = VoiceAllocator.Allocate(planned, spec);
        Assert.Contains(hardware.Notes, x => x.SourceTrack == 0 && x.Role == TrackRole.Lead);
        Assert.Contains(hardware.Notes, x => x.SourceTrack == 1 && x.Role == TrackRole.Bass && x.Voice == 2);
        Assert.Contains(hardware.Notes, x => x.SourceTrack == 3 && x.Role == TrackRole.CounterLead);
        Assert.Contains(hardware.Notes, x => x.SourceTrack == 4 && x.Role == TrackRole.Drums && x.Voice == 3);
        Assert.DoesNotContain(hardware.Notes, x => x.Voice == 0 && x.SourceTrack == 1);
        Assert.Equal(1, hardware.DroppedNotes);
    }

    private static byte[] FormatOneMidi(params byte[][] tracks)
    {
        var result = new List<byte>
        {
            (byte)'M', (byte)'T', (byte)'h', (byte)'d', 0, 0, 0, 6,
            0, 1, (byte)(tracks.Length >> 8), (byte)tracks.Length, 0x03, 0xC0
        };
        foreach (var track in tracks)
        {
            result.AddRange([(byte)'M', (byte)'T', (byte)'r', (byte)'k',
                (byte)(track.Length >> 24), (byte)(track.Length >> 16), (byte)(track.Length >> 8), (byte)track.Length]);
            result.AddRange(track);
        }
        return result.ToArray();
    }

    private static byte[] MelodicTrack(string name, byte program, byte note, byte velocity)
    {
        var bytes = new List<byte> { 0, 0xFF, 0x03, (byte)name.Length };
        bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(name));
        bytes.AddRange([0, 0xC0, program, 0, 0x90, note, velocity, 0x83, 0x60, 0x80, note, 0, 0, 0xFF, 0x2F, 0]);
        return bytes.ToArray();
    }

    private static byte[] DrumTrack(string name, byte note, byte velocity)
    {
        var bytes = new List<byte> { 0, 0xFF, 0x03, (byte)name.Length };
        bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(name));
        bytes.AddRange([0, 0x99, note, velocity, 0x83, 0x60, 0x89, note, 0, 0, 0xFF, 0x2F, 0]);
        return bytes.ToArray();
    }

    private static byte[] Midi(byte[] track)
    {
        var result = new List<byte>
        {
            (byte)'M',(byte)'T',(byte)'h',(byte)'d', 0,0,0,6,
            0,0, 0,1, 1,0xE0,
            (byte)'M',(byte)'T',(byte)'r',(byte)'k',
            (byte)(track.Length >> 24), (byte)(track.Length >> 16), (byte)(track.Length >> 8), (byte)track.Length
        };
        result.AddRange(track);
        return result.ToArray();
    }
}
