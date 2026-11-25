using Microsoft.AspNetCore.Diagnostics;

namespace SmartParking.Assistant.Api.Middlewares;

public static class ApiExceptionHandler
{
    /// <summary>Unexpected error → uniform ApiResponse, no stack trace leaked to the client.</summary>
    public static IApplicationBuilder UseApiExceptionHandler(this IApplicationBuilder app) =>
        app.UseExceptionHandler(error => error.Run(async ctx =>
        {
            // Malformed JSON body → 400, not 500.
            var error = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
            if (error is BadHttpRequestException badRequest)
            {
                ctx.Response.StatusCode = badRequest.StatusCode;
                await ctx.Response.WriteAsJsonAsync(ApiResponse<object>.Fail("Request không hợp lệ (body phải là JSON UTF-8 đúng định dạng).", ErrorCodes.InvalidRequest));
                return;
            }

            // The Backend refused the user's token: 401 so the frontend refreshes it and resends (the turn was not saved)
            if (error is BackendSessionExpiredException)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(ApiResponse<object>.Fail("Phiên đăng nhập đã hết hạn, vui lòng đăng nhập lại.", ErrorCodes.SessionExpired));
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await ctx.Response.WriteAsJsonAsync(ApiResponse<object>.Fail("Đã xảy ra lỗi hệ thống, vui lòng thử lại.", ErrorCodes.InternalError));
        }));
}
