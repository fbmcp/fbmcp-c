// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace Fbmcp.Api.Core.Embeddings;

/// <summary>Turns texts into unit-length vectors with one model.</summary>
public interface IEmbedder
{
    string ModelId { get; }
    int Dimensions { get; }

    /// <summary>SHA-256 of the model file, so a changed file under the same id is noticed.</summary>
    string FileSha256 { get; }

    float[][] Embed(IReadOnlyList<string> texts);
}

/// <summary>The configured embedder, loaded once; null when embeddings are off or no model is set.</summary>
public interface IEmbedderProvider
{
    IEmbedder? Embedder { get; }
}

internal sealed partial class OnnxEmbedderProvider(IOptions<EmbeddingsOptions> options, ILogger<OnnxEmbedderProvider> log) : IEmbedderProvider, IDisposable
{
    private readonly Lazy<OnnxEmbedder?> _embedder = new(() => Load(options.Value, log));

    public IEmbedder? Embedder => _embedder.Value;

    private static OnnxEmbedder? Load(EmbeddingsOptions o, ILogger log)
    {
        if (!o.Enabled || string.IsNullOrWhiteSpace(o.ModelPath))
        {
            LogOff(log);
            return null;
        }
        try
        {
            return new OnnxEmbedder(o);
        }
        catch (Exception ex) when (ex is IOException or OnnxRuntimeException or InvalidOperationException or ArgumentException)
        {
            LogLoadFailed(log, o.ModelPath, ex);
            return null;
        }
    }

    public void Dispose()
    {
        if (_embedder.IsValueCreated)
        {
            _embedder.Value?.Dispose();
        }
    }

    [LoggerMessage(LogLevel.Information, "Embeddings are off (Embeddings:Enabled is false or Embeddings:ModelPath is empty).")]
    private static partial void LogOff(ILogger log);

    [LoggerMessage(LogLevel.Error, "The embedding model in {Path} could not be loaded; embeddings are off.")]
    private static partial void LogLoadFailed(ILogger log, string path, Exception ex);
}

/// <summary>
/// A sentence model in ONNX format (default all-MiniLM-L6-v2): BERT WordPiece tokens, mean pooling
/// over the last hidden state, L2 normalisation. The folder holds model.onnx and vocab.txt.
/// </summary>
internal sealed class OnnxEmbedder : IEmbedder, IDisposable
{
    private readonly InferenceSession _session;
    private readonly BertTokenizer _tokenizer;
    private readonly int _maxTokens;
    private readonly bool _typeIds;
    private readonly string _output;
    private readonly object _gate = new();

    public OnnxEmbedder(EmbeddingsOptions o)
    {
        ArgumentNullException.ThrowIfNull(o);
        // Relative to the program, not the current folder (a Windows service starts in System32).
        string folder = Path.GetFullPath(o.ModelPath, AppContext.BaseDirectory);
        string model = Path.Combine(folder, "model.onnx");
        string vocab = Path.Combine(folder, "vocab.txt");
        using (FileStream f = File.OpenRead(model))
        {
            FileSha256 = Convert.ToHexStringLower(SHA256.HashData(f));
        }
        using var so = new SessionOptions
        {
            IntraOpNumThreads = o.Threads > 0 ? o.Threads : Math.Max(1, Environment.ProcessorCount / 2),
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        _session = new InferenceSession(model, so);
        _tokenizer = BertTokenizer.Create(vocab, new BertOptions { LowerCaseBeforeTokenization = true });
        _maxTokens = o.MaxTokens;
        _typeIds = _session.InputMetadata.ContainsKey("token_type_ids");
        _output = _session.OutputMetadata.ContainsKey("last_hidden_state") ? "last_hidden_state" : _session.OutputMetadata.Keys.First();
        ModelId = o.ModelId;
        Dimensions = Embed(["dimension probe"])[0].Length;
    }

    public string ModelId { get; }
    public int Dimensions { get; private set; }
    public string FileSha256 { get; }

    public float[][] Embed(IReadOnlyList<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count == 0)
        {
            return [];
        }
        List<IReadOnlyList<int>> ids = texts
            .Select(t => _tokenizer.EncodeToIds(t, _maxTokens, addSpecialTokens: true, out _, out _))
            .ToList();
        int len = ids.Max(x => x.Count);
        int n = ids.Count;
        var inputIds = new DenseTensor<long>([n, len]);
        var mask = new DenseTensor<long>([n, len]);
        var types = new DenseTensor<long>([n, len]);
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < ids[i].Count; j++)
            {
                inputIds[i, j] = ids[i][j];
                mask[i, j] = 1;
            }
        }
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", mask),
        };
        if (_typeIds)
        {
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", types));
        }
        float[][] result = new float[n][];
        lock (_gate)
        {
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session.Run(inputs, [_output]);
            Tensor<float> hidden = outputs[0].AsTensor<float>();
            int dim = hidden.Dimensions[2];
            for (int i = 0; i < n; i++)
            {
                float[] v = new float[dim];
                int count = 0;
                for (int j = 0; j < len; j++)
                {
                    if (mask[i, j] == 0)
                    {
                        continue;
                    }
                    count++;
                    for (int k = 0; k < dim; k++)
                    {
                        v[k] += hidden[i, j, k];
                    }
                }
                double norm = 0;
                for (int k = 0; k < dim; k++)
                {
                    v[k] /= Math.Max(1, count);
                    norm += v[k] * v[k];
                }
                norm = Math.Sqrt(norm);
                for (int k = 0; k < dim; k++)
                {
                    v[k] = norm > 0 ? (float)(v[k] / norm) : 0f;
                }
                result[i] = v;
            }
        }
        return result;
    }

    public void Dispose() => _session.Dispose();
}
