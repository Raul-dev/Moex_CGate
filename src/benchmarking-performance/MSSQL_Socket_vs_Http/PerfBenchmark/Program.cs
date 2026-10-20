using BenchmarkDotNet.Running;

namespace PerfBenchmark;

    public enum NetworkProtocolType
    {
        HttpRest = 1,
        Grpc = 2,
        TcpSocket = 3
    }

public static class Program
{
    public static void Main(string[] args)
    {
#if DEBUG
        // Этот код выполнится ТОЛЬКО при сборке в режиме Debug
        Console.WriteLine("Режим отладки (Debug). Запуск метода напрямую...");

        var benchmark = new NetworkProtocolsBenchmark();
        // Вызовите метод инициализации, если он у вас есть (например, [GlobalSetup])
        // benchmark.Setup(); 

        // Вызов вашего целевого метода для отладки

        //benchmark.Test_HttpGet_Parallel();
        //byte[] response = _httpClient.GetByteArrayAsync($"{HttpBase}/{i}").GetAwaiter().GetResult();
#else
    // Этот код выполнится во всех остальных случаях (в режиме Release)
    BenchmarkRunner.Run<NetworkProtocolsBenchmark>();
#endif
    }


}
