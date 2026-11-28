using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using HandPegApp.Compositor.AiBridge;
using HandPegApp.Models;
using HandPegApp.Services;

namespace HandPegApp.Tools.AiWorker;

/// <summary>
/// Pass 6.0C: HTDemucs v4 ONNX 4-stem audio separation handler (Voice/Comms, Game SFX, Music, Drums/Bass).
/// Discovered automatically by <see cref="AiWorkerService"/> via <see cref="IAiJobHandler"/>.
/// Supports both single-chunk streaming (<see cref="DemucsJobMode.SingleChunk"/>) and full-buffer overlap-add
/// (<see cref="DemucsJobMode.FullBuffer"/>) over a named shared PCM mapping, with live progress reporting,
/// cooperative cancellation, sample-accurate framing, and automatic DirectML -&gt; CPU fallback.
/// </summary>
internal sealed unsafe class DemucsHandler : IAiJobHandler, IDisposable
{
    private OrtSession? _session;
    private string _sessionModelPath = "";
    private bool _directMlFailed;

    /// <summary>Public parameterless constructor required by <see cref="AiWorkerService"/> reflection discovery.</summary>
    public DemucsHandler()
    {
    }

    public IReadOnlyList<AiJobKind> Kinds { get; } =
    [
        DemucsWireProtocol.SeparateJobKind,
        DemucsWireProtocol.ProbeJobKind,
    ];

    AiJobStatus IAiJobHandler.Run(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        return (AiJobKind)job.Kind == DemucsWireProtocol.ProbeJobKind
            ? Probe(context, ref job)
            : Separate(context, ref job, window);
    }

    private AiJobStatus Probe(AiWorkerContext context, ref AiJobSlot job)
    {
        var modelPath = DemucsSpec.ResolveModelPath();
        if (!File.Exists(modelPath))
        {
            context.Say("HTDemucs v4 is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        if (!OnnxRuntime.TryLoad(out var runtimeMessage))
        {
            context.Say(runtimeMessage);
            return AiJobStatus.ModelMissing;
        }

        var flags = (DemucsJobFlags)job.Flags;
        var preferDirectMl = flags == DemucsJobFlags.None || (flags & DemucsJobFlags.PreferDirectMl) != 0;
        var allowCpuFallback = flags == DemucsJobFlags.None || (flags & DemucsJobFlags.AllowCpuFallback) != 0;

        var session = EnsureSession(context, modelPath, preferDirectMl, allowCpuFallback);
        job.Width = (int)session.Provider;
        context.Say("HTDemucs v4 ready (" + session.Provider + ").");
        return AiJobStatus.Done;
    }

    private AiJobStatus Separate(AiWorkerContext context, ref AiJobSlot job, Span<byte> window)
    {
        var payloadLength = Math.Clamp(job.InputBytes, 0, window.Length);
        if (!DemucsWireProtocol.TryDecodeMappingPayload(window[..payloadLength], out var mappingName))
        {
            context.Say("Invalid Demucs shared-memory payload.");
            return AiJobStatus.Failed;
        }

        var modelPath = DemucsSpec.ResolveModelPath();
        if (!File.Exists(modelPath))
        {
            context.Say("HTDemucs v4 is not downloaded yet.");
            return AiJobStatus.ModelMissing;
        }

        if (!OnnxRuntime.TryLoad(out var runtimeMessage))
        {
            context.Say(runtimeMessage);
            return AiJobStatus.ModelMissing;
        }

        MemoryMappedFile mapping;
        try
        {
            mapping = MemoryMappedFile.OpenExisting(mappingName);
        }
        catch (FileNotFoundException)
        {
            context.Say("Demucs shared PCM mapping was not found.");
            return AiJobStatus.Failed;
        }

        using (mapping)
        using (var view = mapping.CreateViewAccessor())
        {
            byte* basePtr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            try
            {
                var ptr = basePtr + view.PointerOffset;
                var capacity = view.Capacity;
                if (capacity < DemucsSharedHeader.SizeBytes)
                {
                    context.Say("Demucs shared mapping is smaller than header.");
                    return AiJobStatus.Failed;
                }

                var header = (DemucsSharedHeader*)ptr;
                if (header->Magic != DemucsSharedHeader.MagicValue || header->Version != DemucsSharedHeader.CurrentVersion)
                {
                    context.Say("Demucs shared mapping header mismatch.");
                    return AiJobStatus.Failed;
                }

                if (header->Channels != DemucsSpec.Channels || header->StemCount != DemucsSpec.StemCount || header->TotalSamples <= 0 || header->ChunkSamples < 16)
                {
                    context.Say("Invalid Demucs framing parameters.");
                    return AiJobStatus.Failed;
                }

                if (!ValidateBufferBounds(header, capacity))
                {
                    context.Say("Demucs shared buffer exceeds mapping capacity.");
                    return AiJobStatus.Failed;
                }

                if (IsCancelled(context, header))
                {
                    context.Say("HTDemucs v4 separation cancelled.");
                    return AiJobStatus.Cancelled;
                }

                var flags = (DemucsJobFlags)(header->Flags != 0 ? header->Flags : job.Flags);
                var preferDirectMl = (flags & DemucsJobFlags.PreferDirectMl) != 0;
                var allowCpuFallback = (flags & DemucsJobFlags.AllowCpuFallback) != 0;

                var session = EnsureSession(context, modelPath, preferDirectMl, allowCpuFallback);
                Volatile.Write(ref header->UsedProvider, (int)session.Provider);

                var mode = (DemucsJobMode)header->Mode;
                if (mode == DemucsJobMode.SingleChunk)
                    return RunSingleChunk(context, header, ptr, modelPath, allowCpuFallback, ref job);
                if (mode == DemucsJobMode.FullBuffer)
                    return RunFullBuffer(context, header, ptr, modelPath, flags, allowCpuFallback, ref job);

                context.Say("Unknown Demucs job mode: " + header->Mode + ".");
                return AiJobStatus.Unsupported;
            }
            finally
            {
                view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    private AiJobStatus RunSingleChunk(
        AiWorkerContext context,
        DemucsSharedHeader* header,
        byte* ptr,
        string modelPath,
        bool allowCpuFallback,
        ref AiJobSlot job)
    {
        var chunkSamples = header->ChunkSamples;
        if (header->TotalSamples != chunkSamples)
        {
            context.Say("SingleChunk mode expects TotalSamples == ChunkSamples.");
            return AiJobStatus.Failed;
        }

        if (IsCancelled(context, header))
            return AiJobStatus.Cancelled;

        var inputFloats = new ReadOnlySpan<float>(ptr + header->InputOffsetBytes, DemucsSpec.Channels * chunkSamples);
        var chunkOut = InferChunkWithFallback(context, modelPath, allowCpuFallback, inputFloats, chunkSamples, header);

        if (IsCancelled(context, header))
            return AiJobStatus.Cancelled;

        var outputFloats = new Span<float>(ptr + header->OutputOffsetBytes, DemucsSpec.StemCount * DemucsSpec.Channels * chunkSamples);
        chunkOut.AsSpan(0, outputFloats.Length).CopyTo(outputFloats);

        Volatile.Write(ref header->CompletedChunks, 1);
        job.Width = Volatile.Read(ref header->UsedProvider);
        context.Say("HTDemucs v4 chunk complete (" + (AiExecutionProvider)job.Width + ").");
        return AiJobStatus.Done;
    }

    private AiJobStatus RunFullBuffer(
        AiWorkerContext context,
        DemucsSharedHeader* header,
        byte* ptr,
        string modelPath,
        DemucsJobFlags flags,
        bool allowCpuFallback,
        ref AiJobSlot job)
    {
        var totalSamples = checked((int)header->TotalSamples);
        var chunkSamples = header->ChunkSamples;
        var overlap = double.IsFinite(header->OverlapRatio) ? Math.Clamp(header->OverlapRatio, 0.0, 0.75) : DemucsSpec.DefaultOverlapRatio;
        var power = float.IsFinite(header->TransitionPower) && header->TransitionPower > 0 ? header->TransitionPower : DemucsSpec.DefaultTransitionPower;
        var windowKind = (flags & DemucsJobFlags.RaisedCosineWindow) != 0 ? DemucsWindowKind.RaisedCosine : DemucsWindowKind.TriangularPower;

        var inputL = new ReadOnlySpan<float>(ptr + header->InputOffsetBytes, totalSamples);
        var inputR = new ReadOnlySpan<float>(ptr + header->InputOffsetBytes + (long)totalSamples * sizeof(float), totalSamples);

        var options = new DemucsSeparationOptions
        {
            ChunkSamples = chunkSamples,
            OverlapRatio = overlap,
            TransitionPower = power,
            WindowKind = windowKind,
            AllowCpuFallback = allowCpuFallback,
        };

        var plan = DemucsOverlapAdd.BuildPlan(totalSamples, chunkSamples, overlap);
        Volatile.Write(ref header->TotalChunks, plan.Count);
        Volatile.Write(ref header->CompletedChunks, 0);

        using var cancelSource = new CancellationTokenSource();
        var progress = new ImmediateProgress(p =>
        {
            Volatile.Write(ref header->CompletedChunks, p.CompletedChunks);
            context.Say(string.Create(CultureInfo.InvariantCulture,
                $"HTDemucs v4: chunk {p.CompletedChunks}/{p.TotalChunks} ({p.Fraction * 100:0}%)."));
        });

        DemucsStemBuffers separated;
        try
        {
            separated = DemucsOverlapAdd.Separate(
                inputL,
                inputR,
                header->SampleRate > 0 ? header->SampleRate : DemucsSpec.ModelSampleRate,
                options,
                (chunkPlanar, padded, _) =>
                {
                    if (IsCancelled(context, header))
                        cancelSource.Cancel();
                    cancelSource.Token.ThrowIfCancellationRequested();
                    var result = InferChunkWithFallback(context, modelPath, allowCpuFallback, chunkPlanar.Span, padded, header);
                    if (IsCancelled(context, header))
                        cancelSource.Cancel();
                    cancelSource.Token.ThrowIfCancellationRequested();
                    return result;
                },
                progress,
                cancelSource.Token);
        }
        catch (OperationCanceledException)
        {
            context.Say("HTDemucs v4 separation cancelled.");
            return AiJobStatus.Cancelled;
        }

        // Write canonical 4-stem planar stereo output [4, 2, totalSamples] into shared buffer.
        var outBase = (float*)(ptr + header->OutputOffsetBytes);
        var stemStride = (long)DemucsSpec.Channels * totalSamples;
        for (var s = 0; s < DemucsSpec.StemCount; s++)
        {
            var dstL = new Span<float>(outBase + s * stemStride, totalSamples);
            var dstR = new Span<float>(outBase + s * stemStride + totalSamples, totalSamples);
            separated.LeftByStem[s].AsSpan().CopyTo(dstL);
            separated.RightByStem[s].AsSpan().CopyTo(dstR);
        }

        job.Width = Volatile.Read(ref header->UsedProvider);
        context.Say(string.Create(CultureInfo.InvariantCulture,
            $"HTDemucs v4 complete: {totalSamples} frames ({(AiExecutionProvider)job.Width})."));
        return AiJobStatus.Done;
    }

    private float[] InferChunkWithFallback(
        AiWorkerContext context,
        string modelPath,
        bool allowCpuFallback,
        ReadOnlySpan<float> stereoPlanar,
        int chunkSamples,
        DemucsSharedHeader* header)
    {
        var session = _session ?? EnsureSession(context, modelPath, preferDirectMl: true, allowCpuFallback);
        try
        {
            return RunSessionChunk(session, stereoPlanar, chunkSamples);
        }
        catch (InvalidOperationException ex) when (session.Provider == AiExecutionProvider.DirectML && allowCpuFallback)
        {
            // DirectML can fail at runtime on certain HTDemucs ops (e.g. complex STFT/ISTFT or dynamic 1D convs):
            // fall back once to CPU and retry seamlessly.
            _directMlFailed = true;
            _session?.Dispose();
            _session = null;
            context.Say("HTDemucs v4 DirectML op failed; falling back to CPU (" + ex.Message + ").");
            session = CreateCpuSession(modelPath);
            Volatile.Write(ref header->UsedProvider, (int)session.Provider);
            return RunSessionChunk(session, stereoPlanar, chunkSamples);
        }
    }

    private static float[] RunSessionChunk(OrtSession session, ReadOnlySpan<float> stereoPlanar, int chunkSamples)
    {
        var inputName = session.Inputs.Count > 0 ? session.Inputs[0] : "input";
        var inputData = stereoPlanar[..(DemucsSpec.Channels * chunkSamples)].ToArray();
        var outputs = session.Run([new OrtTensor(inputName, [1, DemucsSpec.Channels, chunkSamples], inputData)]);
        if (outputs.Length == 0)
            throw new InvalidDataException("HTDemucs v4 session returned no output tensors.");

        return ReorderToCanonicalStems(outputs[0], chunkSamples);
    }

    /// <summary>
    /// Converts HTDemucs v4 raw output tensor (<c>[1, 4, 2, T]</c>, <c>[4, 2, T]</c>, or <c>[1, 2, 4, T]</c>)
    /// from native <c>[drums, bass, other, vocals]</c> channel order into HandPeg's canonical 4-stem planar order
    /// (<see cref="AudioStemKind.VoiceComms"/>, <see cref="AudioStemKind.GameSfx"/>, <see cref="AudioStemKind.Music"/>, <see cref="AudioStemKind.DrumsBass"/>).
    /// </summary>
    internal static float[] ReorderToCanonicalStems(OrtTensor tensor, int chunkSamples)
    {
        var expected = DemucsSpec.StemCount * DemucsSpec.Channels * chunkSamples;
        if (tensor.Data.Length < expected)
            throw new InvalidDataException($"HTDemucs output length {tensor.Data.Length} is smaller than expected {expected}.");

        var shape = tensor.Shape;
        var channelBeforeStem = shape.Length == 4 && shape[1] == DemucsSpec.Channels && shape[2] == DemucsSpec.StemCount;

        var canonical = new float[expected];
        var stemStride = DemucsSpec.Channels * chunkSamples;

        for (var k = 0; k < DemucsSpec.StemCount; k++)
        {
            var handPegStem = (AudioStemKind)k;
            var modelStem = AudioStemCatalog.HtDemucsChannelOf(handPegStem);
            var dstBase = k * stemStride;

            if (channelBeforeStem)
            {
                // [1, 2, 4, T]
                var chStride = DemucsSpec.StemCount * chunkSamples;
                var srcL = modelStem * chunkSamples;
                var srcR = chStride + modelStem * chunkSamples;
                tensor.Data.AsSpan(srcL, chunkSamples).CopyTo(canonical.AsSpan(dstBase, chunkSamples));
                tensor.Data.AsSpan(srcR, chunkSamples).CopyTo(canonical.AsSpan(dstBase + chunkSamples, chunkSamples));
            }
            else
            {
                // Standard HTDemucs v4 layout: [1, 4, 2, T] or [4, 2, T]
                var srcBase = modelStem * stemStride;
                tensor.Data.AsSpan(srcBase, stemStride).CopyTo(canonical.AsSpan(dstBase, stemStride));
            }
        }

        return canonical;
    }

    private OrtSession EnsureSession(AiWorkerContext context, string modelPath, bool preferDirectMl, bool allowCpuFallback)
    {
        if (_session is not null && string.Equals(_sessionModelPath, modelPath, StringComparison.OrdinalIgnoreCase))
            return _session;

        _session?.Dispose();
        _session = null;
        _sessionModelPath = "";

        var arguments = context.Arguments;
        var tryDirectMl = preferDirectMl && !_directMlFailed && arguments.Provider == AiExecutionProvider.DirectML;
        if (tryDirectMl)
        {
            var adapter = GpuAdapters.All.FirstOrDefault(a => a.Luid == arguments.Luid && arguments.Luid != 0)?.Index
                ?? Math.Max(arguments.AdapterIndex, 0);
            try
            {
                _session = OrtSession.Create(modelPath, AiExecutionProvider.DirectML, adapter);
                _sessionModelPath = modelPath;
                return _session;
            }
            catch (Exception ex) when (ex is ProviderUnavailableException or InvalidOperationException)
            {
                if (!allowCpuFallback)
                {
                    if (ex is ProviderUnavailableException)
                        throw;
                    throw new ProviderUnavailableException(AiExecutionProvider.DirectML, ex.Message);
                }

                _directMlFailed = true;
                context.Say("HTDemucs v4: DirectML unavailable, falling back to CPU (" + ex.Message + ").");
            }
        }

        return CreateCpuSession(modelPath);
    }

    private OrtSession CreateCpuSession(string modelPath)
    {
        _session = OrtSession.Create(modelPath, AiExecutionProvider.Cpu, -1);
        _sessionModelPath = modelPath;
        return _session;
    }

    private static bool ValidateBufferBounds(DemucsSharedHeader* header, long capacity)
    {
        var totalSamples = header->TotalSamples;
        if (totalSamples <= 0 || header->InputOffsetBytes < DemucsSharedHeader.SizeBytes || header->OutputOffsetBytes < DemucsSharedHeader.SizeBytes)
            return false;

        try
        {
            checked
            {
                var inputBytes = totalSamples * DemucsSpec.Channels * sizeof(float);
                var outputBytes = totalSamples * DemucsSpec.StemCount * DemucsSpec.Channels * sizeof(float);
                return header->InputOffsetBytes + inputBytes <= capacity
                    && header->OutputOffsetBytes + outputBytes <= capacity
                    && (header->InputOffsetBytes + inputBytes <= header->OutputOffsetBytes
                        || header->OutputOffsetBytes + outputBytes <= header->InputOffsetBytes);
            }
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool IsCancelled(AiWorkerContext context, DemucsSharedHeader* header) =>
        Volatile.Read(ref header->CancelRequested) != 0 || context.Parent.WaitOne(0);

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _sessionModelPath = "";
    }

    private sealed class ImmediateProgress(Action<DemucsProgress> onReport) : IProgress<DemucsProgress>
    {
        public void Report(DemucsProgress value) => onReport(value);
    }
}
