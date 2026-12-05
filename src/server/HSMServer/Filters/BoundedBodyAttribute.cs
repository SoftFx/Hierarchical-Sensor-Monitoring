using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Model.ManagementApi;
using Microsoft.AspNetCore.Mvc.Filters;

namespace HSMServer.Filters
{
    /// <summary>
    /// A request body of at most <see cref="MaxBytes"/>, checked before model binding reads it (#2043): a larger one is a
    /// 413 <c>payload_too_large</c> and the action never runs. A body with a Content-Length over the limit is refused at
    /// once (the server reads none of it). A body without one (chunked) is read into memory up to the limit and handed to
    /// binding from there, or refused when it holds more. Kestrel's own limit is not lowered: past it the read throws, and
    /// the pipeline would answer a 500.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class BoundedBodyAttribute(long maxBytes) : Attribute, IAsyncResourceFilter
    {
        public long MaxBytes { get; } = maxBytes;


        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            var http = context.HttpContext;
            var request = http.Request;

            if (request.ContentLength is { } length)
            {
                if (length > MaxBytes)
                {
                    context.Result = TooLarge();
                    return;
                }
            }
            else
            {
                var body = await ReadAtMostAsync(request.Body, MaxBytes + 1, http.RequestAborted);
                http.Response.RegisterForDispose(body);

                if (body.Length > MaxBytes)
                {
                    context.Result = TooLarge();
                    return;
                }

                body.Position = 0;
                request.Body = body;
                request.ContentLength = body.Length;
            }

            await next();
        }


        private Microsoft.AspNetCore.Mvc.ObjectResult TooLarge() =>
            ManagementApiErrors.PayloadTooLarge($"The request body is larger than {MaxBytes} bytes, the most this request takes.");

        private static async Task<MemoryStream> ReadAtMostAsync(Stream source, long limit, CancellationToken token)
        {
            var target = new MemoryStream();
            var buffer = new byte[81920];

            while (target.Length < limit)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - target.Length)), token);

                if (read == 0)
                    break;

                target.Write(buffer, 0, read);
            }

            return target;
        }
    }
}
