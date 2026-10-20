using Grpc.Core;
using Google.Protobuf;
using SqlPerf;

public class MyPositionGrpcService : PositionGrpcService.PositionGrpcServiceBase
{
    private readonly ByteString _grpcPayload;

    public MyPositionGrpcService(byte[] sharedPayload)
    {
        // Оборачиваем ваш готовый массив байт для gRPC без дублирования в памяти (не правда)
        _grpcPayload = ByteString.CopyFrom(sharedPayload);

        // Это обернет массив прямо поверх существующих байт, без их копирования
        //_grpcPayload = UnsafeByteOperations.UnsafeWrap(sharedPayload);
    }

    public override Task<PositionResponse> GetPosition(PositionRequest request, ServerCallContext context)
    {
        return Task.FromResult(new PositionResponse { RawJson = _grpcPayload });
    }
}
