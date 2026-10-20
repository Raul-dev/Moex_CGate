using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SqlPerf;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxConcurrentConnections = 20000;

    // 1. Слушаем старый HTTP порт (8080) только по протоколу HTTP/1.1
    options.Listen(IPAddress.Any, builder.Configuration.GetValue("HttpPort", Protocol.HttpPort), listenOptions =>
    {
        listenOptions.Protocols = HttpProtocols.Http1;
    });

    // 2. Слушаем gRPC порт (50051) только по протоколу HTTP/2 (без TLS)
    options.Listen(IPAddress.Any, builder.Configuration.GetValue("HttpPortgRPC", Protocol.HttpPortgRPC), listenOptions =>
    {
        listenOptions.Protocols = HttpProtocols.Http2;
    });
});

builder.Services.Configure<FormOptions>(options =>
{
    options.ValueLengthLimit = Protocol.PayloadByteLength; //
    options.BufferBody = false; //
});

// Добавляем gRPC в контейнер зависимостей
builder.Services.AddGrpc();
builder.Services.AddGrpcReflection(); // <-- Установите NuGet: Grpс.AspNetCore.Server.Reflection
// Строим один общий массив байт для HTTP и gRPC эндпоинтов
byte[] payload = PositionPayloadBuilder.BuildPayload(); //
builder.Services.AddSingleton<byte[]>(payload);

var app = builder.Build();


// 1. СТАРЫЙ МЕТОД HTTP (Оставляем без изменений)
app.MapGet(Protocol.HttpPathRoot + "/{id:int}", (int id) => //
{
    return Results.Bytes(payload, "application/json"); //
});

// 2. НОВЫЙ МЕТОД gRPC (Привязываем к HttpPathRootgprs)
// Регистрируем сервис, передавая ему фабричный payload, и переопределяем его URL путь на /positiongprs
app.MapGrpcService<MyPositionGrpcService>()
   .WithGroupName(Protocol.HttpPathRootgprс);

// Включаем маппинг рефлексии, чтобы эндпоинты gRPC можно было «сканировать»
app.MapGrpcReflectionService();

app.MapGet("/health", () => Results.Ok("ok")); //

app.Run(); //
