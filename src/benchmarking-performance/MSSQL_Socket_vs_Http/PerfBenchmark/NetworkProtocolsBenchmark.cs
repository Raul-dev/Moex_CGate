using BenchmarkDotNet.Attributes;
using Grpc.Net.Client;
using SqlPerf;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace PerfBenchmark;

[MemoryDiagnoser]
public class NetworkProtocolsBenchmark
{
    [Params(1000)]
    public int Requests { get; set; }

    private HttpClient _httpClient = null!;
    private ConcurrentBag<TcpClient> _tcpPool = null!;
    private GrpcChannel _grpcChannel = null!;
    private PositionGrpcService.PositionGrpcServiceClient _grpcClient = null!;
    private static string HttpBase => $"http://{Protocol.DefaultHost}:{Protocol.HttpPort}{Protocol.HttpPathRoot}";

    [GlobalSetup]
    public async Task SetupAsync()
    {
        // 1. Настройка HTTP/REST клиента
        var httpHandler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _httpClient = new HttpClient(httpHandler) { Timeout = TimeSpan.FromSeconds(60) };

        // 2. Настройка gRPC клиента
        var grpcHandler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true // Критично для параллельного gRPC
        };
        _grpcChannel = GrpcChannel.ForAddress($"http://localhost:{Protocol.HttpPortgRPC}", new GrpcChannelOptions
        {
            HttpHandler = grpcHandler
        });
        _grpcClient = new PositionGrpcService.PositionGrpcServiceClient(_grpcChannel);

        // 3. Настройка и расширение TCP пула сокетов (чтобы хватало на асинхронный залп)
        _tcpPool = new ConcurrentBag<TcpClient>();
        for (int i = 0; i < 200; i++)
        {
            _tcpPool.Add(await ConnectTcpAsync().ConfigureAwait(false));
        }

        // --- ВАЛИДАЦИЯ И ХОЛОДНЫЙ ПРОГРЕВ ВСЕХ ПРОТОКОЛОВ ---
        byte[] httpProbe = await _httpClient.GetByteArrayAsync($"{HttpBase}/1").ConfigureAwait(false);
        EnsurePayloadSize(httpProbe.Length, "HTTP");

        NetworkStream probeStream = (await ConnectTcpAsync().ConfigureAwait(false)).GetStream();
        byte[] tcpPayload = await RoundTripAsync(probeStream, 1).ConfigureAwait(false);
        EnsurePayloadSize(tcpPayload.Length, "TCP");
        probeStream.Close();

        var grpcResponse = await _grpcClient.GetPositionAsync(new PositionRequest { Id = 1 });
        EnsurePayloadSize(grpcResponse.RawJson.Length, "gRPC");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _httpClient?.Dispose();
        _grpcChannel?.Dispose();
        while (_tcpPool != null && _tcpPool.TryTake(out TcpClient? client))
        {
            try { client.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// ОБЩАЯ ПРОЦЕДУРА: Создает и запускает асинхронный параллельный "залп" запросов
    /// </summary>
    public async Task ExecuteParallelNetworkRequests(NetworkProtocolType protocolType)
    {
        Task[] tasks = new Task[Requests];

        for (int i = 0; i < Requests; i++)
        {
            int index = i; // Локальная копия для замыкания
            tasks[i] = protocolType switch
            {
                NetworkProtocolType.HttpRest => ExecuteHttpAsync(index),
                NetworkProtocolType.Grpc => ExecuteGrpcAsync(index),
                NetworkProtocolType.TcpSocket => ExecuteTcpSocketAsync(index),
                _ => throw new ArgumentOutOfRangeException(nameof(protocolType))
            };
        }

        // Ждем завершения всех задач без блокировки физических потоков ОС
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    // --- Изолированные асинхронные микро-процедуры для каждого протокола ---

    private async Task ExecuteHttpAsync(int index)
    {
        byte[] response = await _httpClient.GetByteArrayAsync($"{HttpBase}/{index}").ConfigureAwait(false);
        EnsurePayloadSize(response.Length, "HTTP");
    }

    private async Task ExecuteGrpcAsync(int index)
    {
        var request = new PositionRequest { Id = index };
        PositionResponse response = await _grpcClient.GetPositionAsync(request).ConfigureAwait(false);
        EnsurePayloadSize(response.RawJson.Length, "gRPC");
    }

    private async Task ExecuteTcpSocketAsync(int index)
    {
        // Достаем сокет из пула. Если пуст — открываем новый (поведение SQL CLR)
        if (!_tcpPool.TryTake(out TcpClient? client))
        {
            client = await ConnectTcpAsync().ConfigureAwait(false);
        }

        try
        {
            NetworkStream stream = client.GetStream();
            byte[] response = await RoundTripAsync(stream, index).ConfigureAwait(false);
            EnsurePayloadSize(response.Length, "TCP");

            _tcpPool.Add(client); // Возвращаем живой сокет обратно в пул
        }
        catch
        {
            client.Dispose(); // Сдохший сокет уничтожаем
        }
    }

    // --- КРАСИВЫЕ ТОЧКИ ВХОДА ДЛЯ БЕНЧМАРКА ---

    [Benchmark(Baseline = true, Description = "HTTP REST: Kestrel (асинхронный залп)")]
    public async Task Run_HttpRest() => await ExecuteParallelNetworkRequests(NetworkProtocolType.HttpRest);

    [Benchmark(Description = "gRPC Protobuf: Kestrel (асинхронный залп)")]
    public async Task Run_Grpc() => await ExecuteParallelNetworkRequests(NetworkProtocolType.Grpc);

    [Benchmark(Description = "TCP Socket: Постоянный пул (асинхронный залп)")]
    public async Task Run_TcpSocket() => await ExecuteParallelNetworkRequests(NetworkProtocolType.TcpSocket);


    private static void EnsurePayloadSize(int actual, string channel)
    {
        if (actual != Protocol.PayloadByteLength)
        {
            throw new InvalidOperationException($"{channel}: получено {actual} байт вместо {Protocol.PayloadByteLength}.");
        }
    }

    private static async Task<TcpClient> ConnectTcpAsync()
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(Protocol.DefaultHost, Protocol.TcpPort).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        return client;
    }

    private static async Task<byte[]> RoundTripAsync(NetworkStream stream, int id)
    {
        byte[] request = BitConverter.GetBytes(id);
        byte[] buffer = new byte[Protocol.PayloadByteLength];

        await stream.WriteAsync(request, CancellationToken.None).ConfigureAwait(false);

        int totalRead = 0;
        while (totalRead < Protocol.PayloadByteLength)
        {
            int read = await stream.ReadAsync(
                buffer.AsMemory(totalRead, Protocol.PayloadByteLength - totalRead),
                CancellationToken.None).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException($"Соединение разорвано сервером (прочитано {totalRead} из {Protocol.PayloadByteLength} байт).");
            }
            totalRead += read;
        }
        return buffer;
    }
}
