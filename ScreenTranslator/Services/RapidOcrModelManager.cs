using System.IO;
using System.Net.Http;

namespace ScreenTranslator.Services;

public sealed record RapidOcrDownloadProgress(
  int CompletedFiles,
  int TotalFiles,
  double ProgressFraction,
  string CurrentFileName);

public sealed class RapidOcrModelManager
{
  internal sealed record ModelFileSpec(
    string LocalFileName,
    string DisplayName,
    long MinValidBytes,
    string[] CandidateUrls);

  private static readonly HttpClient SharedHttpClient = CreateHttpClient();

  public static RapidOcrModelManager Default { get; } = new(GetDefaultModelsDirectory());

  internal static IReadOnlyList<ModelFileSpec> RequiredFiles { get; } =
  [
    new(
      "det.onnx",
      "PP-OCRv5 det",
      1_000_000,
      [
        "https://www.modelscope.cn/api/v1/models/RapidAI/RapidOCR/repo?Revision=master&FilePath=onnx/PP-OCRv5/det/ch_PP-OCRv5_det_mobile.onnx",
        "https://huggingface.co/RapidAI/RapidOCR/resolve/main/onnx/PP-OCRv5/det/ch_PP-OCRv5_det_mobile.onnx",
      ]),
    new(
      "cls.onnx",
      "PP-OCRv5 cls",
      200_000,
      [
        "https://www.modelscope.cn/api/v1/models/RapidAI/RapidOCR/repo?Revision=master&FilePath=onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
        "https://huggingface.co/RapidAI/RapidOCR/resolve/main/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
      ]),
    new(
      "rec.onnx",
      "PP-OCRv5 rec",
      4_000_000,
      [
        "https://www.modelscope.cn/api/v1/models/RapidAI/RapidOCR/repo?Revision=master&FilePath=onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx",
        "https://huggingface.co/RapidAI/RapidOCR/resolve/main/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx",
      ]),
    new(
      "dict.txt",
      "PP-OCRv5 dict",
      10_000,
      [
        "https://www.modelscope.cn/api/v1/models/RapidAI/RapidOCR/repo?Revision=master&FilePath=paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile/ppocrv5_dict.txt",
        "https://huggingface.co/RapidAI/RapidOCR/resolve/main/paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile/ppocrv5_dict.txt",
      ]),
  ];

  private readonly SemaphoreSlim _downloadLock = new(1, 1);
  private readonly HttpClient _httpClient;

  public string ModelsDirectory { get; }
  public string DetModelPath => Path.Combine(ModelsDirectory, "det.onnx");
  public string ClsModelPath => Path.Combine(ModelsDirectory, "cls.onnx");
  public string RecModelPath => Path.Combine(ModelsDirectory, "rec.onnx");
  public string DictPath => Path.Combine(ModelsDirectory, "dict.txt");

  public RapidOcrModelManager(string modelsDirectory, HttpClient? httpClient = null)
  {
    ModelsDirectory = modelsDirectory;
    _httpClient = httpClient ?? SharedHttpClient;
  }

  public static string GetDefaultModelsDirectory()
  {
    var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    return Path.Combine(localAppData, "transtools", "models", "ppocr-v5-mobile");
  }

  public bool IsReady
  {
    get
    {
      foreach (var spec in RequiredFiles)
      {
        var path = Path.Combine(ModelsDirectory, spec.LocalFileName);
        if (!IsValidFile(path, spec.MinValidBytes))
          return false;
      }

      return true;
    }
  }

  public long GetInstalledSizeBytes()
  {
    long total = 0;
    foreach (var spec in RequiredFiles)
    {
      var path = Path.Combine(ModelsDirectory, spec.LocalFileName);
      if (File.Exists(path))
      {
        try
        {
          total += new FileInfo(path).Length;
        }
        catch
        {
          // Best-effort size readout.
        }
      }
    }

    return total;
  }

  public async Task EnsureDownloadedAsync(IProgress<RapidOcrDownloadProgress>? progress = null, CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();
    await _downloadLock.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      Directory.CreateDirectory(ModelsDirectory);
      var totalFiles = RequiredFiles.Count;

      for (var index = 0; index < totalFiles; index++)
      {
        ct.ThrowIfCancellationRequested();
        var spec = RequiredFiles[index];
        var targetPath = Path.Combine(ModelsDirectory, spec.LocalFileName);
        if (IsValidFile(targetPath, spec.MinValidBytes))
        {
          progress?.Report(new RapidOcrDownloadProgress(
            index + 1,
            totalFiles,
            (double)(index + 1) / totalFiles,
            spec.DisplayName));
          continue;
        }

        await DownloadFileWithFallbackAsync(spec, targetPath, index, totalFiles, progress, ct).ConfigureAwait(false);
      }
    }
    finally
    {
      _downloadLock.Release();
    }
  }

  public void DeleteModels()
  {
    if (!Directory.Exists(ModelsDirectory))
      return;

    foreach (var spec in RequiredFiles)
    {
      TryDeleteFile(Path.Combine(ModelsDirectory, spec.LocalFileName));
      TryDeleteFile(Path.Combine(ModelsDirectory, spec.LocalFileName + ".part"));
    }
  }

  private async Task DownloadFileWithFallbackAsync(
    ModelFileSpec spec,
    string targetPath,
    int fileIndex,
    int totalFiles,
    IProgress<RapidOcrDownloadProgress>? progress,
    CancellationToken ct)
  {
    Exception? lastError = null;
    foreach (var url in spec.CandidateUrls)
    {
      ct.ThrowIfCancellationRequested();
      var tempPath = targetPath + ".part";
      try
      {
        TryDeleteFile(tempPath);
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var expectedBytes = response.Content.Headers.ContentLength;
        await using (var remote = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var local = File.Create(tempPath))
        {
          var buffer = new byte[81920];
          long copied = 0;
          int read;
          while ((read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
          {
            await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            copied += read;

            var fileFraction = expectedBytes is > 0
              ? Math.Clamp((double)copied / expectedBytes.Value, 0, 1)
              : 0.5;
            var overall = (fileIndex + fileFraction) / totalFiles;
            progress?.Report(new RapidOcrDownloadProgress(fileIndex, totalFiles, overall, spec.DisplayName));
          }
        }

        if (!IsValidFile(tempPath, spec.MinValidBytes))
        {
          throw new InvalidDataException($"Downloaded model file '{spec.LocalFileName}' was unexpectedly small.");
        }

        File.Move(tempPath, targetPath, overwrite: true);
        progress?.Report(new RapidOcrDownloadProgress(
          fileIndex + 1,
          totalFiles,
          (double)(fileIndex + 1) / totalFiles,
          spec.DisplayName));
        return;
      }
      catch (OperationCanceledException)
      {
        TryDeleteFile(tempPath);
        throw;
      }
      catch (Exception ex)
      {
        TryDeleteFile(tempPath);
        lastError = ex;
      }
    }

    throw new InvalidOperationException(
      $"Failed to download OCR model '{spec.LocalFileName}'.",
      lastError);
  }

  private static bool IsValidFile(string path, long minValidBytes)
  {
    if (!File.Exists(path))
      return false;

    try
    {
      return new FileInfo(path).Length >= minValidBytes;
    }
    catch
    {
      return false;
    }
  }

  private static void TryDeleteFile(string path)
  {
    try
    {
      if (File.Exists(path))
        File.Delete(path);
    }
    catch
    {
      // Best-effort cleanup.
    }
  }

  private static HttpClient CreateHttpClient()
  {
    var client = new HttpClient
    {
      Timeout = TimeSpan.FromMinutes(3),
    };
    client.DefaultRequestHeaders.UserAgent.ParseAdd("transtools/1.0");
    return client;
  }
}
