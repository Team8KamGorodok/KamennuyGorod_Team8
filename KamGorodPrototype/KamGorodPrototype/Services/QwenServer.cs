using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace KamGorodPrototype.Services;

internal sealed class QwenServer : IDisposable{
    private const string ModelFileName = "Qwen3-14B-Q4_K_M.gguf";
    private const string ModelAlias = "kamgorod-qwen";

    private readonly string _projectRoot;
    private readonly string _apiKey = Convert.ToHexString(
        RandomNumberGenerator.GetBytes(24));

    private readonly HttpClient _http = new(){
        BaseAddress = new Uri("http://127.0.0.1:8081/"),
        Timeout = TimeSpan.FromMinutes(20)
    };

    private readonly Queue<string> _recentErrors = new();
    private Process? _process;

    public QwenServer(string projectRoot){
        _projectRoot = projectRoot;
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _apiKey);
    }

    public async Task StartAsync(CancellationToken cancellationToken){
        string runtimeDir = Path.Combine(_projectRoot, "analysis", "runtime");
        string exe = Path.Combine(runtimeDir, "llama-server.exe");
        string model = Path.Combine(
            _projectRoot, "analysis", "models", ModelFileName);

        if (!File.Exists(exe))
            throw new FileNotFoundException("Не найден движок Qwen.", exe);

        if (!File.Exists(model))
            throw new FileNotFoundException("Не найден файл модели Qwen.", model);

        var startInfo = new ProcessStartInfo{
            FileName = exe,
            WorkingDirectory = runtimeDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        string[] arguments ={
            "-m", model,
            "--alias", ModelAlias,
            "--host", "127.0.0.1",
            "--port", "8081",
            "-c", "8192",
            "-np", "1",
            "-ngl", "20",
            "--no-webui",
            "--api-key", _apiKey
        };

        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        var process = new Process { StartInfo = startInfo };
        process.ErrorDataReceived += (_, e) =>{
            if (string.IsNullOrWhiteSpace(e.Data))
                return;

            lock (_recentErrors){
                _recentErrors.Enqueue(e.Data.Replace(_apiKey, "***"));
                if (_recentErrors.Count > 12)
                    _recentErrors.Dequeue();
            }
        };

        try{
            cancellationToken.ThrowIfCancellationRequested();
            process.Start();
            _process = process;
            process.BeginErrorReadLine();

            using var deadline =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));

            while (true){
                cancellationToken.ThrowIfCancellationRequested();

                if (process.HasExited){
                    string details;
                    lock (_recentErrors)
                        details = string.Join(Environment.NewLine, _recentErrors);

                    throw new InvalidOperationException(
                        $"Сервер Qwen завершился с кодом {process.ExitCode}.\n{details}");
                }

                try{
                    using var health = await _http.GetAsync("health", deadline.Token);
                    if (health.IsSuccessStatusCode){
                        using var models = await _http.GetAsync("v1/models", deadline.Token);
                        if (models.IsSuccessStatusCode){
                            var json = await models.Content.ReadFromJsonAsync<JsonElement>(
                                cancellationToken: deadline.Token);

                            if (json.GetProperty("data").EnumerateArray().Any(
                                entry => entry.GetProperty("id").GetString() == ModelAlias))
                                return;
                        }
                    }
                }
                catch (HttpRequestException){
                    // При старте процессу нужно время, прежде чем он откроет порт.
                }

                await Task.Delay(500, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested){
            StopProcess();
            throw new TimeoutException("Qwen не загрузилась за 5 минут.");
        }
        catch{
            if (_process is null)
                process.Dispose();
            else
                StopProcess();

            throw;
        }
    }

    private void StopProcess(){
        var process = _process;
        _process = null;

        if (process is null)
            return;

        try{
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException){
            // Процесс уже завершился.
        }
        finally{
            process.Dispose();
        }
    }

    public void Dispose(){
        StopProcess();
        _http.Dispose();
    }
}