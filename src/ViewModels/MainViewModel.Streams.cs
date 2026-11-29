using System.IO;
using HandPegApp.Models;
using HandPegApp.Models.Timeline;
using HandPegApp.Services;

namespace HandPegApp.ViewModels;

// ----- Stream unpacking (all video tracks equal) -----
// Multi-stream recordings expose every audio stream on any track: each becomes a child audio clip on a per-stream lane in the
// track's audio stack, so split/trim/move/fold/delete carry them (TimelineTransaction). Single-stream files keep audio on the clip.
// AudioTracks only describe output tracks.
// Lanes are per track and keyed by StreamOrdinal, so every clip's Nth stream shares the "Stream N" row. A stream can be moved to
// its own lane or an Audio track (MoveSoundToOwnLane; drag onto a video row).
public partial class MainViewModel
{
    /// <summary>
    /// Unpacks a video clip's audio streams into child audio clips on per-ordinal lanes (shared across the track) and mutes the clip
    /// so nothing plays twice. No-op for single-stream files or already-unpacked clips. Internal: the goldens unpack a probed file through it.
    /// </summary>
    internal bool UnpackStreams(Layer view, MediaInfo info, bool undoable)
    {
        if (ClipOf(view) is not { ContentKind: LayerKind.VideoFile, AudioStreamIndex: >= 0 } clip || Document.TrackOf(clip) is not { } track || info.Audio.Count < 2)
            return false;

        var path = clip.SourcePath ?? view.ImagePath;

        // Pass 6.0C: the stream a clip's AI stems were separated from gets no stream clip (its stems stand in for it), so nothing plays
        // twice; its other streams unpack as usual.
        var separated = SeparatedStreamOf(clip, info);
        var added = Edit($"unpack the audio streams of {view.Name}", edit =>
        {
            for (var ordinal = 0; ordinal < info.Audio.Count; ordinal++)
            {
                if (ordinal == separated)
                    continue;

                var stream = info.Audio[ordinal];
                var sound = new Layer
                {
                    Kind = LayerKind.Audio,
                    Name = new AudioTrack(stream).Title,
                    ImagePath = path,
                    HasAudio = true,
                    MediaDuration = Math.Max(info.DurationSeconds, 0),
                    IsVoice = false,
                };
                (sound.AudioCodec, sound.AudioChannels) = (stream.Codec, stream.ChannelLayout.Length > 0 ? stream.ChannelLayout : $"{stream.Channels} ch");

                var made = NewClipFor(sound, clip.Start, clip.End);
                (made.AudioStreamIndex, made.MediaOffset, made.Speed, made.ParentClipId) = (stream.Index, clip.MediaOffset, clip.Speed, clip.Id);
                made.SourceDuration = clip.SourceDuration;

                var lane = StreamLaneOf(track, ordinal, stream.Index, made.Start, made.End);
                if (lane is null)
                {
                    lane = edit.InsertTrack(Document.Tracks.Count, TimelineTrackKind.Audio, $"Stream {ordinal + 1}");
                    lane.StreamOrdinal = ordinal;
                }

                edit.SetTrackParent(lane, track.Id);
                var placed = edit.PlaceClip(lane, made, allowCrossfadeOverlap: false);

                // Clamp to the parent block so differing quantization or a short parent never leaves audio past the picture end.
                if (placed.End > clip.End + 1e-9 && clip.End - placed.Start >= TimelineDocument.MinimumClipSeconds)
                    edit.TrimClipEnd(placed, clip.End);
            }

            clip.AudioStreamIndex = -1;
        }, undoable);

        if (added)
        {
            view.HasAudio = false;
            StatusText = $"{view.Name}: its {info.Audio.Count} audio streams each have a lane in its track's audio stack.";
            RefreshLayerRows();
        }

        return added;
    }

    // The ordinal of the stream a video clip's AI stems came from (its AudioStreamIndex, by file stream number or else as an ordinal),
    // or -1 when it has no stems.
    private int SeparatedStreamOf(TimelineClip clip, MediaInfo info)
    {
        if (info.Audio.Count == 0 || !StemClipsOf(clip.Id).Any())
            return -1;

        for (var ordinal = 0; ordinal < info.Audio.Count; ordinal++)
        {
            if (info.Audio[ordinal].Index == clip.AudioStreamIndex)
                return ordinal;
        }

        return Math.Clamp(clip.AudioStreamIndex, 0, info.Audio.Count - 1);
    }

    // Finds a lane for a stream ordinal with room for [from, to); adds a second lane only on collision. Legacy lanes without an
    // ordinal match by stream number; lanes a stream was manually moved to are never reused.
    private TimelineTrackModel? StreamLaneOf(TimelineTrackModel track, int ordinal, int stream, double from, double to) =>
        SoundLanesOf(track).FirstOrDefault(t => (t.StreamOrdinal == ordinal || (t.StreamOrdinal is null && t.Clips.Count > 0 && t.Clips[0].AudioStreamIndex == stream))
            && !t.Clips.Any(c => c.Start < to && c.End > from));

    /// <summary>
    /// Output audio track for a stream lane (output N carries all Sub-Lanes of ordinal N); null for non-stream rows or ordinals the
    /// last opened file lacks.
    /// </summary>
    public AudioTrack? OutputTrackOf(Layer row) => StreamOrdinalOf(row) is { } ordinal && ordinal < AudioTracks.Count ? AudioTracks[ordinal] : null;

    /// <summary>Stream ordinal of an audio lane ("Stream 1" = 0), or null for non-stream lanes; orders the audio stack.</summary>
    public int? StreamOrdinalOf(Layer row) => TrackOfRow(row) is { Kind: TimelineTrackKind.Audio, StreamOrdinal: >= 0 and var ordinal } ? ordinal : null;

    /// <summary>Stream Sub-Lane header name ("Stream N" until renamed), or null for non-stream rows.</summary>
    public string? StreamLaneName(Layer row) => TrackOfRow(row) is { Kind: TimelineTrackKind.Audio, StreamOrdinal: >= 0 } lane ? lane.DisplayName : null;

    /// <summary>
    /// Renames all Sub-Lanes of a stream ordinal and the matching output track title (ExportSoundPlan prefers the output title, so both
    /// are set). Called per keystroke without its own undo step (the caller takes one on the first keystroke). False for non-stream rows.
    /// </summary>
    public bool RenameStreamLane(Layer row, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || StreamOrdinalOf(row) is not { } ordinal)
            return false;

        var lanes = Document.Tracks.Where(t => t.Kind == TimelineTrackKind.Audio && t.StreamOrdinal == ordinal && t.Name != name).ToList();
        if (lanes.Count > 0)
        {
            Edit($"rename {name}", edit =>
            {
                foreach (var lane in lanes)
                    edit.SetTrack(lane, name: name);
            }, undoable: false);
        }

        if (ordinal < AudioTracks.Count)
            AudioTracks[ordinal].Title = name;
        return true;
    }

    /// <summary>
    /// Moves an audio clip from a shared lane to its own lane under <paramref name="underRow"/>'s video track (or a new Audio track),
    /// keeping time and parent so it still follows the video. An emptied lane is removed. One undo step.
    /// </summary>
    public bool MoveSoundToOwnLane(Layer clip, Layer? underRow)
    {
        if (ClipOf(clip) is not { ContentKind: LayerKind.Audio } model || Document.TrackOf(model) is not { IsLocked: false } from)
            return false;

        TimelineTrackModel? under = null;
        if (underRow is not null)
        {
            if (TrackOfRow(underRow) is not { Kind: TimelineTrackKind.Video or TimelineTrackKind.Switch, IsLocked: false } found)
                return false;
            under = found;
        }

        var moved = Edit(under is null ? $"move {clip.Name} to an Audio track of its own" : $"move {clip.Name} to a lane of its own", edit =>
        {
            edit.MoveClip(model, from, model.Start, insertTrackAtIndex: Document.Tracks.IndexOf(from) + 1, allowCrossfadeOverlap: false);
            var lane = Document.TrackOf(model)!;
            lane.StreamOrdinal = -1;
            edit.SetTrack(lane, name: clip.Name);
            edit.SetTrackParent(lane, under?.Id);
            if (from.Clips.Count == 0)
                edit.RemoveTrack(from);
        });

        if (moved)
        {
            StatusText = under is null ? $"{clip.Name} is on an Audio track of its own." : $"{clip.Name} is on a lane of its own under {underRow!.Name}.";
            RefreshLayerRows();
        }

        return moved;
    }

    /// <summary>Whether an audio clip can move to its own lane under this row's track (drag onto a video row).</summary>
    public bool CanMoveSoundUnder(Layer clip, Layer row) =>
        ClipOf(clip) is { ContentKind: LayerKind.Audio } model && Document.TrackOf(model) is { IsLocked: false }
        && TrackOfRow(row) is { Kind: TimelineTrackKind.Video or TimelineTrackKind.Switch, IsLocked: false };

    /// <summary>Whether a file video clip may have unpackable streams (audio still on the clip).</summary>
    public bool CanUnpackStreams(Layer clip) => ClipOf(clip) is { ContentKind: LayerKind.VideoFile, AudioStreamIndex: >= 0 };

    /// <summary>Probes a clip's file and unpacks its streams (track menu). One undo step.</summary>
    public async Task UnpackAudioStreamsAsync(Layer clip)
    {
        if (await ProbeStreamsAsync(clip) is { } info)
        {
            if (!UnpackStreams(clip, info, undoable: true))
                StatusText = $"{clip.Name} has {info.Audio.Count} audio stream{(info.Audio.Count == 1 ? "" : "s")}: nothing to unpack.";
        }
    }

    private async Task<MediaInfo?> ProbeStreamsAsync(Layer clip)
    {
        var path = clip.ImagePath.Trim().Trim('"');
        if (path.Length == 0 || !FileState.Exists(path))
            return null;

        try
        {
            return await Task.Run(() => MediaProbe.ProbeAsync(path, _shutdown.Token, WorkLane.Background));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Background stream unpack for an opened project's videos (as for new drops). Part of the open: no undo step, and changes before
    /// the first user input fold into the saved state (<see cref="NoteUserInput"/>).
    /// </summary>
    private async Task UnpackProjectStreamsAsync()
    {
        // A probe completing after its tab was backgrounded belongs to another project: no-op (AttachTab restarts unpacking).
        var generation = _projectGeneration;
        _unpacking++;
        try
        {
            foreach (var view in Layers.Where(l => l.ClipId != Guid.Empty && CanUnpackStreams(l)).DistinctBy(l => l.ImagePath, StringComparer.OrdinalIgnoreCase).ToList())
            {
                if (await ProbeStreamsAsync(view) is not { Audio.Count: > 1 } info || generation != _projectGeneration
                    || IsTimelineDragHeld?.Invoke() == true || IsRestoringTimeline)
                {
                    if (generation != _projectGeneration)
                        return;
                    continue;
                }

                // All clips of that file share its lanes.
                foreach (var clip in Layers.Where(l => CanUnpackStreams(l) && string.Equals(l.ImagePath, view.ImagePath, StringComparison.OrdinalIgnoreCase)).ToList())
                    UnpackStreams(clip, info, undoable: false);
            }
        }
        finally
        {
            if (generation == _projectGeneration)
                _unpacking = Math.Max(_unpacking - 1, 0);
        }
    }

    // ----- The master mute -----

    /// <summary>Audio lane tracks in a track's audio stack.</summary>
    private IEnumerable<TimelineTrackModel> SoundLanesOf(TimelineTrackModel track) =>
        Document.Tracks.Where(t => t.Kind == TimelineTrackKind.Audio && t.ParentTrackId == track.Id);

    /// <summary>
    /// Whether a video track produces audio (shows the header speaker): an audio lane with clips, or a clip with audio. Cutout, mask
    /// and image tracks never do (Cutout audio belongs to the source clip).
    /// </summary>
    public bool RowHasOwnSound(Layer row) => TrackOfRow(row) is { } track
        ? SoundLanesOf(track).Any(t => t.Clips.Count > 0) || track.Clips.Any(c => c.HasSound)
        : row.CarriesSound;

    /// <summary>Whether all audio of a video track (clips and lanes) is muted.</summary>
    public bool IsRowSoundMuted(Layer row) => TrackOfRow(row) is { } track && IsSoundMuted(track) is { } muted ? muted : row.IsMuted;

    /// <summary>
    /// Whether an audio track's header shows muted: its clips' switches, or with AI stem Sub-Lanes under it (Pass 6.0C) its whole family
    /// (the stems too), as the header's mute carries them.
    /// </summary>
    public bool IsAudioRowMuted(Layer row) =>
        TrackOfRow(row) is { Kind: TimelineTrackKind.Audio } track && HasStemLanes(track) && IsSoundMuted(track) is { } muted ? muted : row.IsHidden;

    // Whether a track's master mute is on: every clip of its audio stack silent (lane clips hidden) and its own sound off (a video track's
    // clips muted, an audio track's hidden); null when it has no sound at all.
    private bool? IsSoundMuted(TimelineTrackModel track)
    {
        var lanes = SoundLanesOf(track).SelectMany(t => t.Clips).ToList();
        var own = track.Clips.Where(c => c.HasSound).ToList();
        if (lanes.Count == 0 && own.Count == 0)
            return null;
        return lanes.All(c => c.IsHidden) && own.All(c => track.Kind == TimelineTrackKind.Audio ? c.IsHidden : c.IsMuted);
    }

    private bool HasStemLanes(TimelineTrackModel track) => SoundLanesOf(track).Any(AudioStemLanes.IsStemLane);

    /// <summary>Video track header master mute: mutes clip audio and all audio-stack lanes in one undo step; picture unaffected.</summary>
    public void SetTrackSoundMuted(Layer row, bool muted)
    {
        if (TrackOfRow(row) is not { } track)
        {
            row.IsMuted = muted;
            return;
        }

        if (track.Clips.Count == 0 && !SoundLanesOf(track).Any())
        {
            row.IsMuted = muted;
            return;
        }

        Edit(muted ? $"mute the sound of {row.Name}" : $"unmute the sound of {row.Name}", edit => MuteFamily(edit, track, muted));
    }

    // The master mute's edit on a track and its audio stack. Pass 6.0C: a clip unpacked into AI stems stays silent while its stems exist,
    // and a stem a Stem Re-Mix preset muted (its own mute flag) stays hidden, so unmuting never replays the original mix beside its stems
    // or undoes a preset. A video track's clips mute; an audio track's (its stems' source recordings) hide, as audio clips silence.
    private void MuteFamily(ITimelineTransaction edit, TimelineTrackModel track, bool muted)
    {
        var stemSources = StemSourceIds();
        foreach (var clip in track.Clips)
        {
            if (track.Kind == TimelineTrackKind.Audio)
                edit.SetClipFlags(clip, hidden: muted || stemSources.Contains(clip.Id));
            else
                edit.SetClipFlags(clip, muted: muted || stemSources.Contains(clip.Id));
        }

        foreach (var lane in SoundLanesOf(track))
        {
            var stems = AudioStemLanes.IsStemLane(lane);
            foreach (var clip in lane.Clips)
                edit.SetClipFlags(clip, hidden: muted || stemSources.Contains(clip.Id) || stems && clip.IsMuted);
        }
    }

    /// <summary>An audio track header's mute (Pass 6.0C): with AI stem Sub-Lanes under it, its family's master mute; false otherwise.</summary>
    internal bool MuteAudioFamily(ITimelineTransaction edit, TimelineTrackModel track, bool muted)
    {
        if (track.Kind != TimelineTrackKind.Audio || !HasStemLanes(track))
            return false;

        MuteFamily(edit, track, muted);
        return true;
    }

    // Clips whose sound is unpacked into AI stems (their stems' ParentClipId).
    private HashSet<Guid> StemSourceIds() =>
        [.. Document.Tracks.Where(AudioStemLanes.IsStemLane).SelectMany(t => t.Clips).Select(c => c.ParentClipId).OfType<Guid>()];

    // ----- Captions scoped to a track -----

    /// <summary>
    /// Caption sources for a track's or clip's Generate Auto-Captions: exactly its audio streams. Null context (Add Layer menu) means
    /// the whole timeline.
    /// </summary>
    public IReadOnlyList<CaptionSource>? CaptionStreamsOf(object? requested)
    {
        switch (requested)
        {
            case AudioTrack:
                // Last opened file's streams (output track menu).
                return OpenedFile.Length > 0 ? AudioTracks.Select(t => new CaptionSource(CaptionSourceKind.Clip, OpenedFile, t.Index)).ToList() : [];
            case Layer row when TrackOfRow(row) is { } track:
                // A lane resolves to its parent track.
                var owner = row.IsAudio && track.ParentTrackId is { } parentId && Document.Tracks.Find(t => t.Id == parentId) is { } parent ? parent : track;
                var sources = owner.Clips.Concat(SoundLanesOf(owner).SelectMany(t => t.Clips))
                    .Where(c => c.HasSound && c.SourcePath is { Length: > 0 })
                    .Select(c => new CaptionSource(CaptionSourceKind.Clip, c.SourcePath!, Math.Max(c.AudioStreamIndex, 0)))
                    .Distinct().ToList();
                return sources;
            default:
                return null;
        }
    }

    /// <summary>Lane or clip a source plays from, for its Auto-Captions dialog label.</summary>
    private TimelineTrackModel? CaptionLaneOf(CaptionSource source) =>
        CaptionClips(source).Select(c => c.Track).FirstOrDefault(t => t.Kind == TimelineTrackKind.Audio && t.ParentTrackId is not null);

    // ----- Pass 6.0C: Unpack AI Audio Stems (HTDemucs v4) and stem re-mix presets -----
    // Separates one recording's sound (a single-stream clip, a stream Sub-Lane clip or an audio clip) on HandPeg.AiWorker into four
    // sample-aligned stem WAVs (AudioStemService: source-hash + model-version cache), places them as child clips (ParentClipId) on
    // Voice / Comms, Game SFX, Music and Drums / Bass Sub-Lanes of the owning track's audio stack (AudioStemLanes ordinals, shared
    // across clips like stream lanes) and silences the source clip so nothing plays twice. One undo step. Re-mix presets set each
    // stem clip's gain, mute and voice / Auto-Duck role (the AudioMixer's voice ducking). Job state: Shell.AudioStemJobs.

    /// <summary>Whether a clip's sound can be unpacked into AI stems: not a stem itself, no stems yet and none being made.</summary>
    public bool CanUnpackAudioStems(Layer clip) =>
        ClipOf(clip) is { } model && IsStemSource(model) && !Shell.AudioStemJobs.IsRunning(model.Id) && !StemClipsOf(model.Id).Any();

    /// <summary>Whether a clicked clip is a stem or has stems (the Stem Re-Mix menu).</summary>
    public bool HasAudioStems(Layer clip) => StemRootOf(clip) is { } root && StemClipsOf(root).Any();

    /// <summary>Clip menu: separates the clip's sound into four AI stem Sub-Lanes in the background, then places them. One undo step.</summary>
    public async Task UnpackAudioStemsAsync(Layer view)
    {
        if (!CanUnpackAudioStems(view) || ClipOf(view) is not { } model || Document.TrackOf(model) is not { } track
            || !Shell.AudioStemJobs.TryStart(model.Id))
            return;

        var generation = _projectGeneration;
        var (id, name, path) = (model.Id, view.Name, model.SourcePath!);
        var (stream, offset) = (Math.Max(model.AudioStreamIndex, 0), model.MediaOffset);
        var span = model.Duration * SpeedOf(model);
        var ownerId = StemOwnerOf(track).Id;

        // The running job's AI backend (CUDA or DirectML, as its session reports) beside the percentage once the worker names it.
        var progress = new Progress<DemucsProgress>(p =>
        {
            if (generation == _projectGeneration && Shell.AudioStemJobs.IsRunning(id))
                StatusText = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{name}: unpacking AI audio stems ({Math.Clamp(p.Fraction, 0, 1) * 100:0}%{(p.Backend.Length > 0 ? ", " + p.Backend : "")})");
        });

        StatusText = $"{name}: unpacking AI audio stems...";
        DemucsSeparationResult result;
        try
        {
            var service = Shell.AudioStemJobs.Service;
            result = await Task.Run(() => service.SeparateFileAsync(path, stream, offset, span, id, ownerId, null, progress, _shutdown.Token));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or TimeoutException or InvalidDataException)
        {
            AppLog.Write($"Unpack AI Audio Stems of {name}", ex);
            if (generation == _projectGeneration)
                StatusText = $"{name}: AI audio stems failed ({ex.Message})";
            return;
        }
        finally
        {
            Shell.AudioStemJobs.Finish(id);
        }

        if (generation == _projectGeneration)
            PlaceStems(view, id, path, stream, offset, span, result);
    }

    /// <summary>Stem Re-Mix menu: applies a preset's gain, mute and voice / Auto-Duck role to every stem of the clicked group. One undo step.</summary>
    public void ApplyStemRemix(Layer clip, AudioStemRemixPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (StemRootOf(clip) is not { } root || StemClipsOf(root).ToList() is not { Count: > 0 } stems)
            return;

        // A master-muted track stays muted: the preset's mute lives on each stem's own mute flag (which the master mute never writes,
        // MuteFamily), so its unmuted stems sound only once the track is unmuted.
        var masterMuted = stems.Select(s => Document.TrackOf(s.Clip)?.ParentTrackId).Distinct().ToList() is [{ } ownerId]
                          && Document.Tracks.Find(t => t.Id == ownerId) is { } owner && IsSoundMuted(owner) == true;
        Edit($"apply the {preset.Name} stem re-mix", edit =>
        {
            foreach (var (stem, model) in stems)
            {
                var mix = preset.MixOf(stem);
                edit.SetClipGain(model, mix.GainDb);
                edit.SetClipFlags(model, hidden: mix.Muted || masterMuted, muted: mix.Muted);
                if (_views.TryGetValue(model.Id, out var sound))
                    (sound.IsVoice, sound.AutoDuck) = (mix.Voice, mix.Duck);
            }
        });

        RefreshLayerRows();
        StatusText = $"{preset.Name}: stem re-mix applied.";
    }

    // A file clip with sound, on an unlocked track that is not itself a stem Sub-Lane.
    private bool IsStemSource(TimelineClip model) =>
        model is { SourcePath.Length: > 0, Duration: > 0 } and ({ ContentKind: LayerKind.VideoFile, AudioStreamIndex: >= 0 } or { ContentKind: LayerKind.Audio })
        && Document.TrackOf(model) is { IsLocked: false } track && !AudioStemLanes.IsStemLane(track);

    private static double SpeedOf(TimelineClip model) => model.Speed > 0 && double.IsFinite(model.Speed) ? model.Speed : 1;

    // The track whose audio stack takes the stems: a video track, a stream Sub-Lane's parent, or a top-level audio track itself (its
    // stems become its own Sub-Lanes, so its mute and solo carry them and no other recording shares them).
    private TimelineTrackModel StemOwnerOf(TimelineTrackModel track) =>
        track.Kind == TimelineTrackKind.Audio && track.ParentTrackId is { } parentId && Document.Tracks.Find(t => t.Id == parentId) is { } parent
            ? parent
            : track;

    // A stem clip's source clip, or the clicked clip itself when it is not a stem.
    private Guid? StemRootOf(Layer clip) => ClipOf(clip) is not { } model ? null
        : Document.TrackOf(model) is { } track && AudioStemLanes.IsStemLane(track) ? model.ParentClipId : model.Id;

    private IEnumerable<(AudioStemKind Stem, TimelineClip Clip)> StemClipsOf(Guid root) =>
        Document.Tracks.Where(AudioStemLanes.IsStemLane)
            .SelectMany(t => t.Clips.Where(c => c.ParentClipId == root).Select(c => (AudioStemLanes.StemOf(t).GetValueOrDefault(), c)));

    // A stem Sub-Lane for [from, to): an existing lane of that stem with room in the owner's own audio stack (one per stem, shared across
    // the owner's clips), else null.
    private TimelineTrackModel? StemLaneOf(TimelineTrackModel owner, AudioStemKind stem, double from, double to) =>
        SoundLanesOf(owner).FirstOrDefault(t => AudioStemLanes.StemOf(t) == stem && !t.IsLocked && !t.Clips.Any(c => c.Start < to && c.End > from));

    // Places a separation's stems under its (still unchanged) source clip and silences the clip; reports when it was relinked, switched
    // stream, moved off its source span by even one sample (at the separation's rate), was removed or locked, or got stems meanwhile.
    // Internal: the goldens place a made separation through it.
    internal void PlaceStems(Layer view, Guid id, string path, int stream, double offset, double span, DemucsSeparationResult result)
    {
        var rate = result.Group.SampleRate > 0 ? result.Group.SampleRate : DemucsSpec.TimelineSampleRate;
        long Samples(double seconds) => (long)Math.Round(seconds * rate);
        if (ClipOf(view) is not { } now || now.Id != id || !IsStemSource(now) || Document.TrackOf(now) is not { } track || StemClipsOf(id).Any()
            || !string.Equals(now.SourcePath, path, StringComparison.OrdinalIgnoreCase) || Math.Max(now.AudioStreamIndex, 0) != stream
            || Samples(now.MediaOffset) != Samples(offset) || Samples(now.Duration * SpeedOf(now)) != Samples(span))
        {
            StatusText = $"{view.Name} changed while its stems were made: unpack again.";
            return;
        }

        var owner = StemOwnerOf(track);
        var speed = SpeedOf(now);
        var added = Edit($"unpack the AI audio stems of {view.Name}", edit =>
        {
            var insertAt = Document.Tracks.IndexOf(track) + 1;
            foreach (var stem in AudioStemCatalog.All)
            {
                if (result.Group.GetLane(stem) is not { StemFilePath.Length: > 0 } sub)
                    continue;

                var label = AudioStemCatalog.LabelOf(stem);
                var sound = new Layer
                {
                    Kind = LayerKind.Audio,
                    Name = label,
                    ImagePath = sub.StemFilePath,
                    HasAudio = true,
                    MediaDuration = sub.SampleRate > 0 ? (double)sub.SampleCount / sub.SampleRate : span,
                    IsVoice = false,
                };
                (sound.AudioCodec, sound.AudioChannels) = ("pcm_f32le", "stereo");

                var made = NewClipFor(sound, now.Start, now.End);
                (made.AudioStreamIndex, made.MediaOffset, made.Speed, made.ParentClipId) = (0, 0, speed, now.Id);
                made.SourceDuration = sound.MediaDuration;

                var lane = StemLaneOf(owner, stem, made.Start, made.End);
                if (lane is null)
                {
                    // An audio track's own stems sit right under it; a video track's join the end of its audio stack.
                    lane = edit.InsertTrack(owner.Kind == TimelineTrackKind.Audio ? insertAt : Document.Tracks.Count, TimelineTrackKind.Audio, label);
                    lane.StreamOrdinal = AudioStemLanes.OrdinalOf(stem);
                    insertAt = Document.Tracks.IndexOf(lane) + 1;
                }

                edit.SetTrackParent(lane, owner.Id);
                var placed = edit.PlaceClip(lane, made, allowCrossfadeOverlap: false);

                // Clamp to the source block so rounding never leaves stem audio past its end.
                if (placed.End > now.End + 1e-9 && now.End - placed.Start >= TimelineDocument.MinimumClipSeconds)
                    edit.TrimClipEnd(placed, now.End);
            }

            // Audio clips are silenced by hiding (as Sub-Lane clips are); a video clip keeps its picture and mutes its sound.
            if (now.ContentKind == LayerKind.Audio)
                edit.SetClipFlags(now, hidden: true);
            else
                edit.SetClipFlags(now, muted: true);
        });

        if (!added)
        {
            StatusText = $"{view.Name}: its AI audio stems could not be placed.";
            return;
        }

        RefreshLayerRows();
        StatusText = $"{view.Name}: Voice / Comms, Game SFX, Music and Drums / Bass stems unpacked ({(result.FromCache ? "cached" : result.ExecutionProvider)}).";
    }
}
