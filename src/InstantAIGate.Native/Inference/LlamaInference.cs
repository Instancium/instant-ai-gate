namespace InstantAIGate.Native.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Dtos.Status;
using InstantAIGate.Core.Exceptions;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Interfaces.Infrastructure;
using InstantAIGate.Core.Services.Inference;
using InstantAIGate.Core.Services.Infrastructure;
using InstantAIGate.Native.Bindings;
using InstantAIGate.Native.Handles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public class LlamaInference : IInferenceEngine, IDetailedInferenceEngine, IDisposable
{
    private const long BytesPerMegabyte = 1024L * 1024L;
    private readonly IModelManager _modelManager;
    private readonly ILogger<LlamaInference> _logger;
    private readonly IMediaResolver _mediaResolver;
    private readonly ISessionInferenceManager _sessionManager;
    private readonly IBackendFacade _backendFacade;
    private readonly IHardwareTelemetryProvider? _hardwareTelemetryProvider;
    private readonly ResourceGuardSettings _resourceGuardSettings;
    private const int EvalTpsRefreshTokenInterval = 5;
    private bool _disposed;

    public LlamaInference(
        IModelManager modelManager,
        ILogger<LlamaInference> logger,
        IBackendFacade backendFacade,
        IMediaResolver mediaResolver,
        ISessionInferenceManager sessionManager,
        IHardwareTelemetryProvider? hardwareTelemetryProvider = null,
        IOptions<ResourceGuardSettings>? resourceGuardOptions = null)
    {
        _modelManager = modelManager;
        _logger = logger;
        _mediaResolver = mediaResolver;
        _sessionManager = sessionManager;
        _backendFacade = backendFacade;
        _hardwareTelemetryProvider = hardwareTelemetryProvider;
        _resourceGuardSettings = resourceGuardOptions?.Value ?? new ResourceGuardSettings();
    }

    public async Task<int> GetEmbeddingDimensionAsync(string modelId, CancellationToken ct = default)
    {
        using var model = await _modelManager.AcquireModelAsync(modelId, ct);
        return _backendFacade.GetEmbeddingDimension(model.Handle);
    }

    private static IntPtr UnwrapModel(ModelWeights weights) =>
        weights.Handle is LlamaModelHandle mh ? mh.Pointer : throw new InvalidCastException("Invalid model handle.");

    private static IntPtr UnwrapContext(ModelContext ctx) =>
        ctx.Handle is LlamaContextHandle ch ? ch.Pointer : throw new InvalidCastException("Invalid context handle.");

    public async Task<int[]> TokenizeDataAsync(string modelId, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Prompt cannot be empty. Check your ChatML formatting.");
        }

        using var model = await _modelManager.AcquireModelAsync(modelId, ct);
        IntPtr nativeModelPtr = UnwrapModel(model);
        IntPtr vocab = LlamaNative.llama_model_get_vocab(nativeModelPtr);
        bool addBos = LlamaNative.llama_vocab_get_add_bos(vocab);
        byte[] textBytes = Encoding.UTF8.GetBytes(text);
        int[] tokens = new int[textBytes.Length + 64];
        int count = LlamaNative.llama_tokenize(vocab, textBytes, textBytes.Length, tokens, tokens.Length, addBos, true);
        if (count < 0)
        {
            tokens = new int[-count];
            count = LlamaNative.llama_tokenize(vocab, textBytes, textBytes.Length, tokens, tokens.Length, addBos, true);
        }

        if (count <= 0)
        {
            throw new InvalidOperationException($"Failed to tokenize string: '{text}'");
        }

        Array.Resize(ref tokens, count);
        return tokens;
    }

    public Task<string> ApplyChatTemplateAsync(string modelId, IEnumerable<ChatMessage> messages, CancellationToken ct = default)
    {
        return ApplyChatTemplateInternalAsync(modelId, messages, addGenerationPrompt: true, ct);
    }

    private async Task<string> ApplyChatTemplateInternalAsync(
        string modelId,
        IEnumerable<ChatMessage> messages,
        bool addGenerationPrompt,
        CancellationToken ct)
    {
        using var model = await _modelManager.AcquireModelAsync(modelId, ct);
        IntPtr nativeModelPtr = UnwrapModel(model);
        IntPtr tmplPtr = LlamaNative.llama_model_chat_template(nativeModelPtr, null);
        string tmpl = tmplPtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(tmplPtr)! : "chatml";
        var msgList = messages.ToList();
        var nativeMessages = new LlamaNative.llama_chat_message[msgList.Count];
        for (int i = 0; i < msgList.Count; i++)
        {
            var sb = new StringBuilder();
            var parts = msgList[i].Parts ?? new List<MessageContent> { new TextContent(msgList[i].Content) };
            foreach (var part in parts)
            {
                if (part is not TextContent) sb.Append("<__media__>\n");
            }

            foreach (var part in parts)
            {
                if (part is TextContent textPart) sb.Append(textPart.Text);
            }

            nativeMessages[i] = new LlamaNative.llama_chat_message
            {
                role = msgList[i].Role,
                content = sb.ToString()
            };
        }

        int requiredSize = LlamaNative.llama_chat_apply_template(
            tmpl, nativeMessages, (nuint)nativeMessages.Length, addGenerationPrompt, null, 0);
        if (requiredSize < 0)
        {
            throw new InvalidOperationException("Failed to apply chat template.");
        }

        byte[] buffer = new byte[requiredSize + 1];
        int finalSize = LlamaNative.llama_chat_apply_template(
            tmpl, nativeMessages, (nuint)nativeMessages.Length, addGenerationPrompt, buffer, buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, finalSize);
    }

    /// <inheritdoc />
    public async Task DecodeMessagesAsync(
        string sessionId,
        IReadOnlyList<ChatMessage> messages,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(messages);
        if (!_sessionManager.TryGetSessionRepoId(sessionId, out var repoId) || string.IsNullOrEmpty(repoId))
        {
            throw new KeyNotFoundException($"Active session '{sessionId}' was not found.");
        }

        if (messages.Count == 0)
        {
            return;
        }

        foreach (ChatMessage message in messages)
        {
            ArgumentNullException.ThrowIfNull(message, nameof(messages));
        }

        using var sessionGate = await _sessionManager.AcquireSessionExecutionGateAsync(sessionId, ct);
        var inferenceCtx = await _sessionManager.GetOrCreateContextAsync(sessionId, ct);
        using var model = await _modelManager.AcquireModelAsync(repoId, ct);
        IntPtr ctxHandle = UnwrapContext(inferenceCtx.TextContext);
        IntPtr modelHandle = UnwrapModel(model);
        IntPtr vocab = LlamaNative.llama_model_get_vocab(modelHandle);
        IntPtr mtmdCtxHandle = inferenceCtx.VisionContext?.Handle is MtmdVisionHandle vh ? vh.Pointer : IntPtr.Zero;
        int pastTokens = _sessionManager.GetPastTokensCount(sessionId);
        string formatted = await ApplyChatTemplateInternalAsync(repoId, messages, addGenerationPrompt: false, ct);
        if (string.IsNullOrWhiteSpace(formatted))
        {
            return;
        }

        int[] deltaTokens = await TokenizeDataAsync(repoId, formatted, ct);
        if (pastTokens > 0 && deltaTokens.Length > 0)
        {
            int bosTokenId = LlamaNative.llama_vocab_bos(vocab);
            if (deltaTokens[0] == bosTokenId)
            {
                var slicedTokens = new int[deltaTokens.Length - 1];
                Array.Copy(deltaTokens, 1, slicedTokens, 0, slicedTokens.Length);
                deltaTokens = slicedTokens;
            }
        }

        var mediaParts = messages
            .SelectMany(m => m.Parts ?? Array.Empty<MessageContent>())
            .Where(p => p is not TextContent)
            .ToList();
        using var mediaContext = mediaParts.Count > 0
            ? await _mediaResolver.ResolveMediaAsync(mediaParts, ct)
            : null;
        var localImagePaths = mediaContext?.LocalFilePaths;
        if (deltaTokens.Length == 0 && (localImagePaths == null || localImagePaths.Count == 0))
        {
            return;
        }

        var activeConfig = _modelManager.GetModelSettings(repoId) ?? _modelManager.GetActiveSettings(repoId);
        uint maxContextLimit = activeConfig != null ? (uint)activeConfig.ContextSize : LlamaNative.llama_n_ctx(ctxHandle);
        int maxBatchSize = activeConfig?.BatchSize > 0 ? activeConfig.BatchSize : 512;

        if ((localImagePaths == null || localImagePaths.Count == 0) && pastTokens + deltaTokens.Length > maxContextLimit)
        {
            throw new ContextOverflowException(
                sessionId,
                pastTokens,
                deltaTokens.Length,
                reservedTokens: 0,
                (int)maxContextLimit);
        }

        int currentPos = pastTokens;
        int decodedPromptTokens = 0;
        bool contextInvalidated = false;

        try
        {
            if (mtmdCtxHandle != IntPtr.Zero && localImagePaths != null && localImagePaths.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var bitmapHandles = new List<MtmdNative.MtmdBitmapHandle>();
                IntPtr[] bitmapPtrs = new IntPtr[localImagePaths.Count];
                try
                {
                    var opt = MtmdNative.mtmd_helper_init_opt_default();
                    for (int i = 0; i < localImagePaths.Count; i++)
                    {
                        var bmpWrapper = MtmdNative.mtmd_helper_bitmap_init_from_file(
                            mtmdCtxHandle, localImagePaths[i], false, opt);
                        if (bmpWrapper.Bitmap == IntPtr.Zero)
                        {
                            throw new InvalidOperationException("Failed to load image.");
                        }

                        var handle = new MtmdNative.MtmdBitmapHandle(bmpWrapper.Bitmap);
                        bitmapHandles.Add(handle);
                        bitmapPtrs[i] = handle.DangerousGetHandle();
                    }

                    string dimensionsSummary = DescribeBitmapDimensions(bitmapPtrs);
                    IntPtr rawHandle = MtmdNative.mtmd_input_chunks_init();
                    using var chunksHandle = new MtmdNative.MtmdInputChunksHandle(rawHandle);
                    IntPtr textPtr = Marshal.StringToCoTaskMemUTF8(formatted);
                    try
                    {
                        var inputText = new MtmdInputText
                        {
                            Text = textPtr,
                            TextLen = (UIntPtr)Encoding.UTF8.GetByteCount(formatted),
                            AddSpecial = pastTokens == 0,
                            ParseSpecial = true
                        };
                        int tokResult = MtmdNative.mtmd_tokenize(
                            mtmdCtxHandle, chunksHandle, ref inputText, bitmapPtrs, (UIntPtr)bitmapPtrs.Length);
                        if (tokResult != 0)
                        {
                            throw new InvalidOperationException($"mtmd_tokenize failed with code: {tokResult}");
                        }

                        (int exactTotalTokens, int exactTotalPositions, int exactVisionTokens, int maxSingleImageTokens) =
                            MeasureTokenizedChunks(chunksHandle);
                        int effectiveIncoming = Math.Max(exactTotalTokens, exactTotalPositions);
                        if (pastTokens + effectiveIncoming > maxContextLimit)
                        {
                            throw new ContextOverflowException(
                                sessionId,
                                pastTokens,
                                effectiveIncoming,
                                reservedTokens: 0,
                                (int)maxContextLimit);
                        }

                        AssertVisionSafetyAndHeadroom(
                            sessionId,
                            repoId,
                            activeConfig,
                            bitmapPtrs.Length,
                            dimensionsSummary,
                            exactTotalTokens,
                            exactTotalPositions,
                            exactVisionTokens,
                            maxSingleImageTokens);

                        int evalResult;
                        try
                        {
                            evalResult = MtmdNative.mtmd_helper_eval_chunks(
                                mtmdCtxHandle, ctxHandle, chunksHandle, pastTokens, 0, maxBatchSize, logits_last: false, out int newPos);
                            currentPos = newPos;
                        }
                        catch (SEHException seh)
                        {
                            contextInvalidated = true;
                            await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                            throw CreateNativeFaultException(sessionId, repoId, "multimodal prefill (mtmd_helper_eval_chunks)", seh, isVision: true);
                        }

                        if (evalResult != 0)
                        {
                            contextInvalidated = true;
                            await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                            throw new GatewayOperationException(
                                sessionId,
                                GatewayErrorCode.InferenceFailed,
                                $"mtmd_helper_eval_chunks failed with code {evalResult}. Session context was released cleanly to protect gateway stability.");
                        }

                        decodedPromptTokens = deltaTokens.Length;
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(textPtr);
                    }
                }
                finally
                {
                    foreach (var handle in bitmapHandles)
                    {
                        handle.Dispose();
                    }
                }
            }
            else
            {
                var batch = LlamaNative.llama_batch_init(maxBatchSize, 0, 1);
                try
                {
                    for (int i = 0; i < deltaTokens.Length; i += maxBatchSize)
                    {
                        ct.ThrowIfCancellationRequested();
                        int evalBatchSize = Math.Min(deltaTokens.Length - i, maxBatchSize);
                        unsafe
                        {
                            int* tokenPtr = (int*)batch.Token;
                            int* posPtr = (int*)batch.Pos;
                            int* nSeqIdPtr = (int*)batch.NSeqId;
                            int** seqIdPtr = (int**)batch.SeqId;
                            byte* logitsPtr = (byte*)batch.Logits;
                            for (int j = 0; j < evalBatchSize; j++)
                            {
                                tokenPtr[j] = deltaTokens[i + j];
                                posPtr[j] = currentPos + j;
                                nSeqIdPtr[j] = 1;
                                seqIdPtr[j][0] = 0;
                                logitsPtr[j] = 0;
                            }
                        }

                        batch.NTokens = evalBatchSize;
                        int decodeRes;
                        try
                        {
                            decodeRes = LlamaNative.llama_decode(ctxHandle, batch);
                        }
                        catch (SEHException seh)
                        {
                            contextInvalidated = true;
                            await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                            throw CreateNativeFaultException(sessionId, repoId, "message prefill (llama_decode)", seh, isVision: false);
                        }

                        if (decodeRes != 0)
                        {
                            contextInvalidated = true;
                            await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                            throw new InvalidOperationException(
                                $"llama_decode failed during message prefill with code: {decodeRes}");
                        }

                        currentPos += evalBatchSize;
                        decodedPromptTokens += evalBatchSize;
                    }
                }
                finally
                {
                    LlamaNative.llama_batch_free(batch);
                }
            }
        }
        finally
        {
            if (!contextInvalidated)
            {
                if (currentPos != pastTokens)
                {
                    _sessionManager.UpdatePastTokensCount(sessionId, currentPos);
                }

                if (decodedPromptTokens > 0)
                {
                    int[] toAppend = decodedPromptTokens == deltaTokens.Length
                        ? deltaTokens
                        : deltaTokens[..decodedPromptTokens];
                    _sessionManager.AppendSessionTokens(sessionId, toAppend);
                }
            }
        }
    }

    public async Task<EmbeddingResponse> GenerateEmbeddingsAsync(
        string modelId,
        EmbeddingRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            throw new ArgumentException("Input text cannot be empty for embedding generation.", nameof(request));
        }

        using var model = await _modelManager.AcquireModelAsync(modelId, ct);
        IntPtr nativeModelPtr = UnwrapModel(model);
        var activeSettings = _modelManager.GetModelSettings(modelId) ?? _modelManager.GetActiveSettings(modelId);
        if (activeSettings == null || !activeSettings.Embeddings)
        {
            throw new InvalidOperationException(
                $"Model '{modelId}' is not configured for embeddings. " +
                "Ensure ModelSettings.Embeddings is true in hardware profile.");
        }

        using var context = await _modelManager.AcquireContextAsync(modelId, ct);
        IntPtr ctxHandle = UnwrapContext(context.TextContext);
        IntPtr vocab = LlamaNative.llama_model_get_vocab(nativeModelPtr);
        byte[] textBytes = Encoding.UTF8.GetBytes(request.Text);
        int[] tokens = new int[textBytes.Length + 64];
        bool addBos = LlamaNative.llama_vocab_get_add_bos(vocab);
        int count = LlamaNative.llama_tokenize(vocab, textBytes, textBytes.Length, tokens, tokens.Length, addBos, true);
        if (count < 0)
        {
            tokens = new int[-count];
            count = LlamaNative.llama_tokenize(vocab, textBytes, textBytes.Length, tokens, tokens.Length, addBos, true);
        }

        if (count <= 0)
        {
            throw new InvalidOperationException($"Failed to tokenize input text for embedding: '{request.Text}'");
        }

        Array.Resize(ref tokens, count);
        if (request.MaxTokens.HasValue && tokens.Length > request.MaxTokens.Value)
        {
            Array.Resize(ref tokens, request.MaxTokens.Value);
        }

        uint maxContextLimit = activeSettings.ContextSize > 0
            ? (uint)activeSettings.ContextSize
            : LlamaNative.llama_n_ctx(ctxHandle);
        if (tokens.Length > maxContextLimit)
        {
            throw new ContextOverflowException(
                "embedding",
                0,
                tokens.Length,
                0,
                (int)maxContextLimit);
        }

        int maxBatchSize = activeSettings.BatchSize > 0 ? activeSettings.BatchSize : 512;
        var batch = LlamaNative.llama_batch_init(maxBatchSize, 0, 1);
        try
        {
            for (int i = 0; i < tokens.Length; i += maxBatchSize)
            {
                ct.ThrowIfCancellationRequested();
                int evalBatchSize = Math.Min(tokens.Length - i, maxBatchSize);
                unsafe
                {
                    int* tokenPtr = (int*)batch.Token;
                    int* posPtr = (int*)batch.Pos;
                    int* nSeqIdPtr = (int*)batch.NSeqId;
                    int** seqIdPtr = (int**)batch.SeqId;
                    byte* logitsPtr = (byte*)batch.Logits;
                    for (int j = 0; j < evalBatchSize; j++)
                    {
                        tokenPtr[j] = tokens[i + j];
                        posPtr[j] = i + j;
                        nSeqIdPtr[j] = 1;
                        seqIdPtr[j][0] = 0;
                        logitsPtr[j] = 1;
                    }
                }

                batch.NTokens = evalBatchSize;
                int decodeRes;
                try
                {
                    decodeRes = LlamaNative.llama_decode(ctxHandle, batch);
                }
                catch (SEHException seh)
                {
                    context.SuppressPool = true;
                    throw CreateNativeFaultException(null, modelId, "embedding generation (llama_decode)", seh, isVision: false);
                }

                if (decodeRes != 0)
                {
                    context.SuppressPool = true;
                    throw new InvalidOperationException($"llama_decode failed for embedding generation with code: {decodeRes}");
                }
            }
        }
        finally
        {
            LlamaNative.llama_batch_free(batch);
        }

        float[]? rawEmbeddings = _backendFacade.GetEmbeddings(context.TextContext.Handle, 0);
        if (rawEmbeddings == null || rawEmbeddings.Length == 0)
        {
            throw new InvalidOperationException("Failed to extract embeddings from context. Model may not support embeddings.");
        }

        if (request.Normalize)
        {
            double norm = 0;
            for (int i = 0; i < rawEmbeddings.Length; i++)
            {
                norm += rawEmbeddings[i] * rawEmbeddings[i];
            }

            norm = Math.Sqrt(norm);
            if (norm > 0)
            {
                for (int i = 0; i < rawEmbeddings.Length; i++)
                {
                    rawEmbeddings[i] = (float)(rawEmbeddings[i] / norm);
                }
            }
        }

        return new EmbeddingResponse(
            Embedding: rawEmbeddings,
            TokenCount: tokens.Length,
            EmbeddingDimension: rawEmbeddings.Length);
    }

    public async IAsyncEnumerable<string> StreamDeltaGenerationAsync(
        string sessionId,
        ChatMessage deltaMessage,
        InferenceSettings? overrideSettings = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var delta in StreamDeltaEventsAsync(sessionId, deltaMessage, overrideSettings, ct))
        {
            if (!string.IsNullOrEmpty(delta.Content))
            {
                yield return delta.Content;
            }
        }
    }

    public async IAsyncEnumerable<SessionTokenDelta> StreamDeltaEventsAsync(
        string sessionId,
        ChatMessage deltaMessage,
        InferenceSettings? overrideSettings = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessionManager.TryGetSessionRepoId(sessionId, out var repoId) || string.IsNullOrEmpty(repoId))
        {
            throw new KeyNotFoundException($"Active session '{sessionId}' was not found.");
        }

        using var sessionGate = await _sessionManager.AcquireSessionExecutionGateAsync(sessionId, ct);
        using var turnScope = _sessionManager.BeginTurnCancellation(sessionId, ct);
        CancellationToken turnCt = turnScope.Token;
        var inferenceCtx = await _sessionManager.GetOrCreateContextAsync(sessionId, turnCt);
        using var model = await _modelManager.AcquireModelAsync(repoId, turnCt);
        IntPtr ctxHandle = UnwrapContext(inferenceCtx.TextContext);
        IntPtr modelHandle = UnwrapModel(model);
        IntPtr vocab = LlamaNative.llama_model_get_vocab(modelHandle);
        IntPtr mtmdCtxHandle = inferenceCtx.VisionContext?.Handle is MtmdVisionHandle vh ? vh.Pointer : IntPtr.Zero;
        int pastTokens = _sessionManager.GetPastTokensCount(sessionId);
        string formattedDelta = await ApplyChatTemplateInternalAsync(repoId, new[] { deltaMessage }, addGenerationPrompt: true, turnCt);
        int[] deltaTokens = await TokenizeDataAsync(repoId, formattedDelta, turnCt);
        if (pastTokens > 0 && deltaTokens.Length > 0)
        {
            int bosTokenId = LlamaNative.llama_vocab_bos(vocab);
            if (deltaTokens[0] == bosTokenId)
            {
                var slicedTokens = new int[deltaTokens.Length - 1];
                Array.Copy(deltaTokens, 1, slicedTokens, 0, slicedTokens.Length);
                deltaTokens = slicedTokens;
            }
        }

        var activeConfig = _modelManager.GetModelSettings(repoId) ?? _modelManager.GetActiveSettings(repoId);
        uint maxContextLimit = activeConfig != null ? (uint)activeConfig.ContextSize : LlamaNative.llama_n_ctx(ctxHandle);
        int maxBatchSize = activeConfig?.BatchSize > 0 ? activeConfig.BatchSize : 512;
        var mediaParts = deltaMessage.Parts?.Where(p => p is not TextContent).ToList() ?? new List<MessageContent>();
        using var mediaContext = mediaParts.Count > 0
            ? await _mediaResolver.ResolveMediaAsync(mediaParts, turnCt)
            : null;
        var localImagePaths = mediaContext?.LocalFilePaths;

        int requiredReserve = overrideSettings?.MaxTokens > 0
            ? Math.Min(overrideSettings.MaxTokens, (int)(maxContextLimit * 0.5))
            : 256;

        bool hasVisionInput = mtmdCtxHandle != IntPtr.Zero && localImagePaths != null && localImagePaths.Count > 0;
        if (!hasVisionInput && pastTokens + deltaTokens.Length + requiredReserve > maxContextLimit)
        {
            throw new ContextOverflowException(
                sessionId,
                pastTokens,
                deltaTokens.Length,
                requiredReserve,
                (int)maxContextLimit);
        }

        int currentPos = pastTokens;
        int syncedPastTokens = pastTokens;
        int decodedPromptTokens = 0;
        int syncedPromptTokens = 0;
        var generatedTokens = new List<int>();
        int syncedGeneratedTokens = 0;
        bool contextInvalidated = false;

        void SyncSessionCounters()
        {
            if (contextInvalidated)
            {
                return;
            }

            if (currentPos != syncedPastTokens)
            {
                _sessionManager.UpdatePastTokensCount(sessionId, currentPos);
                syncedPastTokens = currentPos;
            }

            if (decodedPromptTokens > syncedPromptTokens)
            {
                int count = decodedPromptTokens - syncedPromptTokens;
                int[] promptSlice = new int[count];
                Array.Copy(deltaTokens, syncedPromptTokens, promptSlice, 0, count);
                _sessionManager.AppendSessionTokens(sessionId, promptSlice);
                syncedPromptTokens = decodedPromptTokens;
            }

            if (generatedTokens.Count > syncedGeneratedTokens)
            {
                int count = generatedTokens.Count - syncedGeneratedTokens;
                int[] genSlice = new int[count];
                generatedTokens.CopyTo(syncedGeneratedTokens, genSlice, 0, count);
                _sessionManager.AppendSessionTokens(sessionId, genSlice);
                syncedGeneratedTokens = generatedTokens.Count;
            }
        }

        _backendFacade.ResetContextPerformance(inferenceCtx.TextContext.Handle);
        var promptStopwatch = Stopwatch.StartNew();
        bool cancelledByClient = false;

        try
        {
            if (hasVisionInput)
            {
                if (turnScope.IsTurnCancellationRequested)
                {
                    cancelledByClient = true;
                }
                else
                {
                    turnCt.ThrowIfCancellationRequested();
                    var bitmapHandles = new List<MtmdNative.MtmdBitmapHandle>();
                    IntPtr[] bitmapPtrs = new IntPtr[localImagePaths!.Count];
                    try
                    {
                        var opt = MtmdNative.mtmd_helper_init_opt_default();
                        for (int i = 0; i < localImagePaths.Count; i++)
                        {
                            var bmpWrapper = MtmdNative.mtmd_helper_bitmap_init_from_file(
                                mtmdCtxHandle, localImagePaths[i], false, opt);
                            if (bmpWrapper.Bitmap == IntPtr.Zero)
                            {
                                throw new InvalidOperationException("Failed to load image.");
                            }

                            var handle = new MtmdNative.MtmdBitmapHandle(bmpWrapper.Bitmap);
                            bitmapHandles.Add(handle);
                            bitmapPtrs[i] = handle.DangerousGetHandle();
                        }

                        string dimensionsSummary = DescribeBitmapDimensions(bitmapPtrs);
                        IntPtr rawHandle = MtmdNative.mtmd_input_chunks_init();
                        using var chunksHandle = new MtmdNative.MtmdInputChunksHandle(rawHandle);
                        IntPtr textPtr = Marshal.StringToCoTaskMemUTF8(formattedDelta);
                        try
                        {
                            var inputText = new MtmdInputText
                            {
                                Text = textPtr,
                                TextLen = (UIntPtr)Encoding.UTF8.GetByteCount(formattedDelta),
                                AddSpecial = pastTokens == 0,
                                ParseSpecial = true
                            };
                            int tokResult = MtmdNative.mtmd_tokenize(
                                mtmdCtxHandle, chunksHandle, ref inputText, bitmapPtrs, (UIntPtr)bitmapPtrs.Length);
                            if (tokResult != 0)
                            {
                                throw new InvalidOperationException($"mtmd_tokenize failed with code: {tokResult}");
                            }

                            (int exactTotalTokens, int exactTotalPositions, int exactVisionTokens, int maxSingleImageTokens) =
                                MeasureTokenizedChunks(chunksHandle);
                            int effectiveIncoming = Math.Max(exactTotalTokens, exactTotalPositions);
                            if (pastTokens + effectiveIncoming + requiredReserve > maxContextLimit)
                            {
                                throw new ContextOverflowException(
                                    sessionId,
                                    pastTokens,
                                    effectiveIncoming,
                                    requiredReserve,
                                    (int)maxContextLimit);
                            }

                            AssertVisionSafetyAndHeadroom(
                                sessionId,
                                repoId,
                                activeConfig,
                                bitmapPtrs.Length,
                                dimensionsSummary,
                                exactTotalTokens,
                                exactTotalPositions,
                                exactVisionTokens,
                                maxSingleImageTokens);

                            int evalResult;
                            int newPos;
                            try
                            {
                                evalResult = MtmdNative.mtmd_helper_eval_chunks(
                                    mtmdCtxHandle, ctxHandle, chunksHandle, pastTokens, 0, maxBatchSize, true, out newPos);
                            }
                            catch (SEHException seh)
                            {
                                contextInvalidated = true;
                                await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                                throw CreateNativeFaultException(sessionId, repoId, "vision evaluation (mtmd_helper_eval_chunks)", seh, isVision: true);
                            }

                            if (evalResult != 0)
                            {
                                contextInvalidated = true;
                                await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                                throw new GatewayOperationException(
                                    sessionId,
                                    GatewayErrorCode.InferenceFailed,
                                    $"mtmd_helper_eval_chunks failed with code {evalResult}. Session context was released cleanly to protect gateway stability.");
                            }

                            currentPos = newPos;
                            decodedPromptTokens = deltaTokens.Length;
                        }
                        finally
                        {
                            Marshal.FreeCoTaskMem(textPtr);
                        }
                    }
                    finally
                    {
                        foreach (var handle in bitmapHandles)
                        {
                            handle.Dispose();
                        }
                    }
                }
            }
            else
            {
                var batch = LlamaNative.llama_batch_init(maxBatchSize, 0, 1);
                try
                {
                    for (int i = 0; i < deltaTokens.Length; i += maxBatchSize)
                    {
                        if (turnScope.IsTurnCancellationRequested)
                        {
                            cancelledByClient = true;
                            break;
                        }

                        turnCt.ThrowIfCancellationRequested();
                        int evalBatchSize = Math.Min(deltaTokens.Length - i, maxBatchSize);
                        unsafe
                        {
                            int* tokenPtr = (int*)batch.Token;
                            int* posPtr = (int*)batch.Pos;
                            int* nSeqIdPtr = (int*)batch.NSeqId;
                            int** seqIdPtr = (int**)batch.SeqId;
                            byte* logitsPtr = (byte*)batch.Logits;
                            for (int j = 0; j < evalBatchSize; j++)
                            {
                                tokenPtr[j] = deltaTokens[i + j];
                                posPtr[j] = currentPos + j;
                                nSeqIdPtr[j] = 1;
                                seqIdPtr[j][0] = 0;
                                logitsPtr[j] = (byte)((i + j == deltaTokens.Length - 1) ? 1 : 0);
                            }
                        }

                        batch.NTokens = evalBatchSize;
                        int decodeRes;
                        try
                        {
                            decodeRes = LlamaNative.llama_decode(ctxHandle, batch);
                        }
                        catch (SEHException seh)
                        {
                            contextInvalidated = true;
                            await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                            throw CreateNativeFaultException(sessionId, repoId, "prompt ingestion (llama_decode)", seh, isVision: false);
                        }

                        if (decodeRes != 0)
                        {
                            contextInvalidated = true;
                            await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                            throw new InvalidOperationException(
                                $"llama_decode failed on prompt ingestion with code: {decodeRes}");
                        }

                        currentPos += evalBatchSize;
                        decodedPromptTokens += evalBatchSize;
                    }
                }
                finally
                {
                    LlamaNative.llama_batch_free(batch);
                }
            }

            promptStopwatch.Stop();
            SyncSessionCounters();
            if (cancelledByClient)
            {
                yield return new SessionTokenDelta(sessionId, string.Empty, IsDone: true, FinishReason: "cancelled");
                yield break;
            }

            var promptPerf = _backendFacade.GetContextPerformance(inferenceCtx.TextContext.Handle);
            double promptTps = PerformanceMetricsCalculator.ComputePromptTps(promptPerf);
            if (promptTps <= 0.0 && decodedPromptTokens > 0)
            {
                double elapsedPromptMs = Math.Max(0.1, promptStopwatch.Elapsed.TotalMilliseconds);
                promptTps = PerformanceMetricsCalculator.ComputeTps(decodedPromptTokens, elapsedPromptMs);
            }

            _sessionManager.UpdateSessionPerformance(sessionId, promptTps, evalTps: 0.0);
            var samplerParams = LlamaNative.llama_sampler_chain_default_params();
            IntPtr samplerChain = LlamaNative.llama_sampler_chain_init(samplerParams);
            try
            {
                // Order: top_k narrows candidates before penalties/DRY (per llama.h),
                // DRY with a 2048-token window and no newline breakers prevents whole-paragraph loops,
                // and presence penalty damps motif collapse on Qwen3 models.
                LlamaNative.llama_sampler_chain_add(
                    samplerChain,
                    LlamaNative.llama_sampler_init_top_k(overrideSettings?.TopK ?? 40));

                int nVocab = LlamaNative.llama_vocab_n_tokens(vocab);
                int penaltyLastN = overrideSettings?.PenaltyLastN ?? 256;
                float repeatPenalty = overrideSettings?.RepeatPenalty ?? 1.1f;
                if (nVocab > 0 && penaltyLastN != 0 && repeatPenalty > 0.0f)
                {
                    LlamaNative.llama_sampler_chain_add(
                        samplerChain,
                        LlamaNative.llama_sampler_init_penalties(
                            nVocab,
                            penaltyLastN,
                            repeatPenalty,
                            0.0f,
                            0.4f));
                }

                IntPtr drySampler = LlamaNative.llama_sampler_init_dry(
                    vocab,
                    dryMultiplier: 0.8f,
                    dryBase: 1.75f,
                    dryAllowedLength: 4,
                    dryPenaltyLastN: 2048,
                    seqBreakers: IntPtr.Zero,
                    numBreakers: 0);
                if (drySampler != IntPtr.Zero)
                {
                    LlamaNative.llama_sampler_chain_add(samplerChain, drySampler);
                }

                LlamaNative.llama_sampler_chain_add(
                    samplerChain,
                    LlamaNative.llama_sampler_init_top_p(overrideSettings?.TopP ?? 0.9f, 1));
                LlamaNative.llama_sampler_chain_add(
                    samplerChain,
                    LlamaNative.llama_sampler_init_temp(overrideSettings?.Temperature ?? 0.7f));
                LlamaNative.llama_sampler_chain_add(
                    samplerChain,
                    LlamaNative.llama_sampler_init_dist(
                        overrideSettings?.Seed ?? (uint)Random.Shared.Next()));

                int headroom = (int)maxContextLimit - currentPos;
                if (headroom <= 0)
                {
                    throw new ContextOverflowException(sessionId, currentPos, 0, 1, (int)maxContextLimit);
                }

                int maxTokensToGenerate = overrideSettings?.MaxTokens is > 0
                    ? (int)Math.Min(overrideSettings.MaxTokens, headroom)
                    : headroom;
                int generatedCount = 0;
                var utf8Decoder = new BpeStreamDecoder();
                byte[] tokenPieceBuffer = new byte[64];
                var pendingChunks = new Queue<string>();
                var repetitionGuard = new RepetitionGuard();
                bool loopDetected = false;
                bool hitEog = false;
                var evalStopwatch = Stopwatch.StartNew();
                var singleTokenBatch = LlamaNative.llama_batch_init(1, 0, 1);
                try
                {
                    while (generatedCount < maxTokensToGenerate)
                    {
                        if (turnScope.IsTurnCancellationRequested)
                        {
                            cancelledByClient = true;
                            break;
                        }

                        turnCt.ThrowIfCancellationRequested();
                        // llama_sampler_sample invokes llama_sampler_accept internally (see llama.h).
                        int newTokenId = LlamaNative.llama_sampler_sample(samplerChain, ctxHandle, -1);
                        if (LlamaNative.llama_vocab_is_eog(vocab, newTokenId))
                        {
                            // Commit the EOG token (e.g. <|im_end|>) into KV-cache without computing logits
                            // so subsequent turns see properly closed ChatML turn boundaries.
                            if (currentPos < maxContextLimit)
                            {
                                unsafe
                                {
                                    ((int*)singleTokenBatch.Token)[0] = newTokenId;
                                    ((int*)singleTokenBatch.Pos)[0] = currentPos;
                                    ((int*)singleTokenBatch.NSeqId)[0] = 1;
                                    ((int**)singleTokenBatch.SeqId)[0][0] = 0;
                                    ((byte*)singleTokenBatch.Logits)[0] = 0;
                                }

                                singleTokenBatch.NTokens = 1;
                                if (LlamaNative.llama_decode(ctxHandle, singleTokenBatch) == 0)
                                {
                                    currentPos++;
                                    generatedTokens.Add(newTokenId);
                                }
                            }

                            hitEog = true;
                            break;
                        }

                        if (repetitionGuard.Feed(newTokenId))
                        {
                            loopDetected = true;
                            _logger.LogWarning(
                                "Degenerate repetition loop detected in session '{SessionId}' after {Count} tokens. Aborting generation.",
                                sessionId, generatedCount);
                            break;
                        }

                        unsafe
                        {
                            ((int*)singleTokenBatch.Token)[0] = newTokenId;
                            ((int*)singleTokenBatch.Pos)[0] = currentPos;
                            ((int*)singleTokenBatch.NSeqId)[0] = 1;
                            ((int**)singleTokenBatch.SeqId)[0][0] = 0;
                            ((byte*)singleTokenBatch.Logits)[0] = 1;
                        }

                        singleTokenBatch.NTokens = 1;
                        int decodeRes;
                        try
                        {
                            decodeRes = LlamaNative.llama_decode(ctxHandle, singleTokenBatch);
                        }
                        catch (SEHException seh)
                        {
                            contextInvalidated = true;
                            await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                            throw CreateNativeFaultException(sessionId, repoId, "token generation (llama_decode)", seh, isVision: false);
                        }

                        if (decodeRes != 0)
                        {
                            contextInvalidated = true;
                            await _sessionManager.InvalidateContextAsync(sessionId, CancellationToken.None);
                            throw new InvalidOperationException($"llama_decode failed: {decodeRes}");
                        }

                        currentPos++;
                        generatedTokens.Add(newTokenId);
                        generatedCount++;
                        int nPieces = LlamaNative.llama_token_to_piece(
                            vocab, newTokenId, tokenPieceBuffer, tokenPieceBuffer.Length,
                            lstrip: 0, special: false);
                        if (nPieces < 0)
                        {
                            tokenPieceBuffer = new byte[-nPieces];
                            nPieces = LlamaNative.llama_token_to_piece(
                                vocab, newTokenId, tokenPieceBuffer, tokenPieceBuffer.Length,
                                lstrip: 0, special: false);
                        }

                        if (nPieces > 0)
                        {
                            utf8Decoder.Feed(tokenPieceBuffer, nPieces, chunk => pendingChunks.Enqueue(chunk));
                            while (pendingChunks.TryDequeue(out var readyChunk))
                            {
                                yield return new SessionTokenDelta(sessionId, readyChunk);
                            }
                        }

                        if (generatedCount % EvalTpsRefreshTokenInterval == 0)
                        {
                            var genPerf = _backendFacade.GetContextPerformance(inferenceCtx.TextContext.Handle);
                            double liveEvalTps = PerformanceMetricsCalculator.ComputeEvalTps(genPerf);
                            if (liveEvalTps <= 0.0 && generatedCount > 0)
                            {
                                liveEvalTps = PerformanceMetricsCalculator.ComputeTps(
                                    generatedCount,
                                    Math.Max(0.1, evalStopwatch.Elapsed.TotalMilliseconds));
                            }

                            _sessionManager.UpdateSessionPerformance(sessionId, promptTps, liveEvalTps);
                        }
                    }
                }
                finally
                {
                    LlamaNative.llama_batch_free(singleTokenBatch);
                }

                var finalPerf = _backendFacade.GetContextPerformance(inferenceCtx.TextContext.Handle);
                double finalPromptTps = PerformanceMetricsCalculator.ComputePromptTps(finalPerf);
                if (finalPromptTps <= 0.0)
                {
                    finalPromptTps = promptTps;
                }

                double finalEvalTps = PerformanceMetricsCalculator.ComputeEvalTps(finalPerf);
                if (finalEvalTps <= 0.0 && generatedCount > 0)
                {
                    finalEvalTps = PerformanceMetricsCalculator.ComputeTps(
                        generatedCount,
                        Math.Max(0.1, evalStopwatch.Elapsed.TotalMilliseconds));
                }

                _sessionManager.UpdateSessionPerformance(sessionId, finalPromptTps, finalEvalTps);
                utf8Decoder.Flush(chunk => pendingChunks.Enqueue(chunk));
                while (pendingChunks.TryDequeue(out var finalChunk))
                {
                    yield return new SessionTokenDelta(sessionId, finalChunk);
                }

                if (loopDetected)
                {
                    yield return new SessionTokenDelta(sessionId, "\n[generation stopped: repetitive loop detected]");
                }

                if (utf8Decoder.PendingByteCount > 0)
                {
                    _logger.LogWarning(
                        "Stream ended with {Count} undecoded UTF-8 byte(s) in session '{SessionId}'.",
                        utf8Decoder.PendingByteCount, sessionId);
                }

                string finishReason = cancelledByClient
                    ? "cancelled"
                    : loopDetected
                        ? "repetition_loop"
                        : (!hitEog && generatedCount >= maxTokensToGenerate ? "length" : "stop");
                if (string.Equals(finishReason, "length", StringComparison.Ordinal))
                {
                    string limitSource = overrideSettings?.MaxTokens is > 0 && overrideSettings.MaxTokens < headroom
                        ? $"MaxTokens={maxTokensToGenerate}"
                        : $"ContextSize={maxContextLimit} (headroom={headroom})";
                    _logger.LogWarning(
                        "Generation for session '{SessionId}' was truncated by {LimitSource} after {GeneratedCount} tokens " +
                        "(currentPos={CurrentPos}/{ContextSize}, finish_reason=length).",
                        sessionId, limitSource, generatedCount, currentPos, maxContextLimit);
                }

                SyncSessionCounters();
                yield return new SessionTokenDelta(sessionId, string.Empty, IsDone: true, FinishReason: finishReason);
            }
            finally
            {
                LlamaNative.llama_sampler_free(samplerChain);
            }
        }
        finally
        {
            SyncSessionCounters();
        }
    }

    private static string DescribeBitmapDimensions(IntPtr[] bitmapPtrs)
    {
        if (bitmapPtrs.Length == 0)
        {
            return "none";
        }

        var parts = new string[bitmapPtrs.Length];
        for (int i = 0; i < bitmapPtrs.Length; i++)
        {
            uint nx = MtmdNative.mtmd_bitmap_get_nx(bitmapPtrs[i]);
            uint ny = MtmdNative.mtmd_bitmap_get_ny(bitmapPtrs[i]);
            parts[i] = $"{nx}x{ny}";
        }

        return string.Join(", ", parts);
    }

    private static (int TotalTokens, int TotalPositions, int TotalVisionTokens, int MaxSingleImageTokens) MeasureTokenizedChunks(
        MtmdNative.MtmdInputChunksHandle chunksHandle)
    {
        IntPtr rawChunks = chunksHandle.DangerousGetHandle();
        nuint chunkCount = MtmdNative.mtmd_input_chunks_size(rawChunks);
        int totalTokens = 0;
        int totalPositions = 0;
        int totalVisionTokens = 0;
        int maxSingleImageTokens = 0;

        for (nuint i = 0; i < chunkCount; i++)
        {
            IntPtr chunk = MtmdNative.mtmd_input_chunks_get(rawChunks, i);
            if (chunk == IntPtr.Zero)
            {
                continue;
            }

            int tokens = (int)MtmdNative.mtmd_input_chunk_get_n_tokens(chunk);
            int pos = MtmdNative.mtmd_input_chunk_get_n_pos(chunk);
            totalTokens += tokens > 0 ? tokens : pos;
            totalPositions += pos > 0 ? pos : tokens;

            IntPtr imageTokensPtr = MtmdNative.mtmd_input_chunk_get_tokens_image(chunk);
            if (imageTokensPtr != IntPtr.Zero)
            {
                int imgTok = (int)MtmdNative.mtmd_image_tokens_get_n_tokens(imageTokensPtr);
                int imgPos = MtmdNative.mtmd_image_tokens_get_n_pos(imageTokensPtr);
                int actualImageTokens = imgTok > 0 ? imgTok : (tokens > 0 ? tokens : imgPos);
                totalVisionTokens += actualImageTokens;
                if (actualImageTokens > maxSingleImageTokens)
                {
                    maxSingleImageTokens = actualImageTokens;
                }
            }
        }

        return (totalTokens, totalPositions, totalVisionTokens, maxSingleImageTokens);
    }

    private void AssertVisionSafetyAndHeadroom(
        string sessionId,
        string repoId,
        ModelSettings? activeConfig,
        int imageCount,
        string dimensionsSummary,
        int totalTokens,
        int totalPositions,
        int visionTokenCount,
        int maxSingleImageTokens)
    {
        HardwareMetricsDto? hw = null;
        try
        {
            hw = _hardwareTelemetryProvider?.CaptureMetrics();
        }
        catch
        {
        }

        string vramDiag = ResourceHeadroomEvaluator.FormatVramDiagnostic(hw);
        _logger.LogInformation(
            "Vision pre-flight for session {SessionId} on '{RepoId}': {ImageCount} image(s) [{Dimensions}], " +
            "{VisionTokens} vision tokens (max single={MaxSingleTokens}, total tokens={TotalTokens}, mrope pos={TotalPositions}), {VramDiag}.",
            sessionId,
            repoId,
            imageCount,
            dimensionsSummary,
            visionTokenCount,
            maxSingleImageTokens,
            totalTokens,
            totalPositions,
            vramDiag);

        if (!_resourceGuardSettings.EnableVramPreFlightGuard)
        {
            return;
        }

        if (_resourceGuardSettings.MaxVisionTokensPerImage > 0
            && maxSingleImageTokens > _resourceGuardSettings.MaxVisionTokensPerImage)
        {
            string capMessage =
                $"Image [{dimensionsSummary}] produces {maxSingleImageTokens} vision tokens on '{repoId}', " +
                $"exceeding the safe native vision encoder ceiling ({_resourceGuardSettings.MaxVisionTokensPerImage} tokens). " +
                $"Context was NOT modified. {vramDiag}. " +
                "Lower image resolution or switch Image Quality from Original to Balanced/Compact on the client, " +
                "or raise InstantAIGate:ResourceGuard:MaxVisionTokensPerImage on the server.";
            _logger.LogWarning("Pre-flight vision token ceiling rejected turn in session {SessionId}: {Message}", sessionId, capMessage);
            throw new GatewayOperationException(sessionId, GatewayErrorCode.InsufficientVram, capMessage);
        }

        if (activeConfig is null || activeConfig.GpuLayerCount <= 0 || hw is null || hw.VramTotalBytes <= 0 || hw.VramUsedBytes <= 0)
        {
            return;
        }

        long availableBytes = Math.Max(0L, hw.VramTotalBytes - hw.VramUsedBytes);
        long requiredBytes = ResourceHeadroomEvaluator.EstimateRequiredVisionVramBytes(
            visionTokenCount,
            _resourceGuardSettings);

        if (availableBytes < requiredBytes)
        {
            long freeMb = availableBytes / BytesPerMegabyte;
            long requiredMb = requiredBytes / BytesPerMegabyte;
            long totalMb = hw.VramTotalBytes / BytesPerMegabyte;
            string message =
                $"Insufficient GPU VRAM for multimodal vision evaluation on '{repoId}' " +
                $"([{dimensionsSummary}], {visionTokenCount} vision tokens require ~{requiredMb} MB free, but only {freeMb} MB of {totalMb} MB is free). " +
                "Context was NOT modified. Lower image resolution / switch to Compact preset on the client, " +
                "or reduce ContextSize / offload embeddings to CPU on the server.";
            _logger.LogWarning("Pre-flight VRAM guard rejected vision turn in session {SessionId}: {Message}", sessionId, message);
            throw new GatewayOperationException(sessionId, GatewayErrorCode.InsufficientVram, message);
        }
    }

    private GatewayOperationException CreateNativeFaultException(
        string? sessionId,
        string repoId,
        string stage,
        SEHException exception,
        bool isVision)
    {
        HardwareMetricsDto? hw = null;
        try
        {
            hw = _hardwareTelemetryProvider?.CaptureMetrics();
        }
        catch
        {
        }

        string vramDiag = ResourceHeadroomEvaluator.FormatVramDiagnostic(hw);
        string hint = isVision
            ? "This typically indicates GPU VRAM exhaustion during vision encoding. Lower image resolution / preset on the client or reduce ContextSize on the server."
            : "This typically indicates GPU VRAM exhaustion or a native driver reset. The faulted context was released cleanly.";

        string message =
            $"Native backend fault during {stage} for '{repoId}' (0x{exception.HResult:X8}). {vramDiag}. {hint}";

        _logger.LogError(exception, "Contained native SEHException in session {SessionId}: {Message}", sessionId ?? "none", message);

        return new GatewayOperationException(
            sessionId,
            GatewayErrorCode.InsufficientVram,
            message,
            exception);
    }

    public void Dispose()
    {
        _disposed = true;
    }
}