using Microsoft.AspNetCore.Diagnostics;

namespace SmartParking.Assistant.Api.Middlewares;

public static class ApiExceptionHandler
{
    /// <summary>Lỗi không lường trước → ApiResponse thống nhất, không lộ stack trace cho client.</summary>
    public static IApplicationBuilder UseApiExceptionHandler(this IApplicationBuilder app) =>
        app.UseExceptionHandler(error => error.Run(async ctx =>
        {
            // Body JSON sai định dạng → 400, không phải 500.
            if (ctx.Features.Get<IExceptionHandlerFeature>()?.Error is BadHttpRequestException badRequest)
            {
                ctx.Response.StatusCode = badRequest.StatusCode;
                await ctx.Response.WriteAsJsonAsync(ApiResponse<object>.Fail("Request không hợp lệ (body phải là JSON UTF-8 đúng định dạng).", ErrorCodes.InvalidRequest));
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await ctx.Response.WriteAsJsonAsync(ApiResponse<object>.Fail("Đã xảy ra lỗi hệ thống, vui lòng thử lại.", ErrorCodes.InternalError));
        }));
}
