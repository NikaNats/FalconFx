using System.Security.Claims;
using System.Threading.Channels;
using FalconFX.MatchingEngine.Models;
using FalconFX.Protos;
using Microsoft.AspNetCore.Http;
using Grpc.Core;

namespace FalconFX.MatchingEngine.Services;

public sealed class GrpcOrderService(
    EngineWorker engine,
    ILogger<GrpcOrderService> logger,
    OrderRateLimiter? rateLimiter = null) : OrderService.OrderServiceBase
{
    private const int MaxInFlightPerStream = 16_384;

    public override async Task StreamOrders(
        IAsyncStreamReader<SubmitOrderRequest> requestStream,
        IServerStreamWriter<OrderExecutionAck> responseStream,
        ServerCallContext context)
    {
        var httpContext = TryGetHttpContext(context);
        var authenticatedAccountId = ResolveAuthenticatedAccountId(httpContext);
        var clientKey = authenticatedAccountId is { } id
            ? $"account:{id}"
            : $"address:{httpContext?.Connection.RemoteIpAddress}";

        // A permit is held from the moment an order is read until its ack is on the wire, so the
        // ack channel can never overflow (no lost acks) and a client that stops reading throttles
        // only itself. The matching thread only ever does a non-blocking TryWrite.
        var acks = Channel.CreateBounded<OrderExecutionAck>(
            new BoundedChannelOptions(MaxInFlightPerStream)
            {
                SingleWriter = false,
                SingleReader = true
            });
        using var inFlightGate = new SemaphoreSlim(MaxInFlightPerStream, MaxInFlightPerStream);
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);

        // Open input plus every order still inside the engine; the channel completes at zero.
        long pending = 1;

        void Settle()
        {
            if (Interlocked.Decrement(ref pending) == 0) acks.Writer.TryComplete();
        }

        void Reply(long orderId, bool accepted, int rejectReason, string message)
            => acks.Writer.TryWrite(new OrderExecutionAck
            {
                OrderId = orderId,
                Accepted = accepted,
                RejectReason = rejectReason,
                Message = message
            });

        Action<OrderAck> onProcessed = ack =>
        {
            Reply(ack.OrderId, ack.Accepted, ack.RejectReason, ack.Message);
            Settle();
        };

        async Task WriteAcksAsync()
        {
            try
            {
                await foreach (var ack in acks.Reader.ReadAllAsync(stream.Token).ConfigureAwait(false))
                {
                    await responseStream.WriteAsync(ack, stream.Token).ConfigureAwait(false);
                    inFlightGate.Release();
                }
            }
            catch
            {
                // Acks can no longer be delivered: stop reading orders too, otherwise the
                // reader would wait on the gate forever.
                await stream.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        var writerTask = WriteAcksAsync();

        try
        {
            while (await requestStream.MoveNext(stream.Token).ConfigureAwait(false))
            {
                var request = requestStream.Current;

                // Prevent IDOR / STP spoofing: the authenticated principal owns the AccountId.
                var accountId = request.AccountId;
                if (authenticatedAccountId is { } authId)
                {
                    if (accountId != 0 && accountId != authId)
                        throw new RpcException(new Status(
                            StatusCode.PermissionDenied,
                            "Order AccountId does not match authenticated principal."));

                    accountId = authId;
                }

                if (rateLimiter is not null &&
                    !await rateLimiter.AcquireAsync(clientKey, stream.Token).ConfigureAwait(false))
                    throw new RpcException(new Status(
                        StatusCode.ResourceExhausted, "Order rate limit exceeded."));

                await inFlightGate.WaitAsync(stream.Token).ConfigureAwait(false);

                if (OrderRequestValidator.Validate(request) is { } error)
                {
                    Reply(request.Id, false, (int)OrderResult.Rejected_InvalidOrder, error);
                    continue;
                }

                var envelope = request.Action == OrderAction.Cancel
                    ? OrderEnvelope.Cancel(request.Id, accountId, request.Symbol, onProcessed: onProcessed)
                    : new OrderEnvelope(
                        new Order(
                            request.Id,
                            (OrderSide)request.Side,
                            request.Price,
                            request.Quantity,
                            accountId,
                            request.Symbol,
                            (OrderExecutionType)request.OrderType),
                        OnProcessed: onProcessed);

                Interlocked.Increment(ref pending);
                try
                {
                    if (!engine.TryEnqueueOrder(envelope))
                        await engine.EnqueueOrderAsync(envelope, stream.Token).ConfigureAwait(false);
                }
                catch
                {
                    Settle();
                    throw;
                }
            }
        }
        catch (RpcException)
        {
            throw;
        }
        catch (IOException)
        {
            logger.LogInformation("Client disconnected stream.");
        }
        catch (OperationCanceledException) when (stream.IsCancellationRequested)
        {
            // Client went away, or the writer failed (surfaced below).
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error in order stream");
            throw new RpcException(new Status(StatusCode.Internal, "Order stream failed."));
        }
        finally
        {
            Settle(); // input is closed; the writer ends after the last pending ack

            try
            {
                await writerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stream.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
                logger.LogInformation("Client disconnected stream.");
            }
        }
    }

    private static HttpContext? TryGetHttpContext(ServerCallContext context)
    {
        try
        {
            return context.GetHttpContext();
        }
        catch (InvalidOperationException)
        {
            // Non-ASP.NET hosts (unit tests / direct gRPC) have no principal to bind to.
            return null;
        }
    }

    private static long? ResolveAuthenticatedAccountId(HttpContext? httpContext)
    {
        var user = httpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
            return null;

        var claim = user.FindFirstValue("account_id") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!long.TryParse(claim, out var accountId) || accountId <= 0)
            throw new RpcException(new Status(
                StatusCode.PermissionDenied,
                "Authenticated token is missing a valid numeric 'account_id' claim."));

        return accountId;
    }
}
