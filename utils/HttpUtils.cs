using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using NeoModLoader.services;

namespace NeoModLoader.utils;

/// <summary>
/// This class is made as utility to make http request easier. Maybe not, just for myself --inmny.
/// </summary>
public static class HttpUtils
{
    public const string LocalHost = "127.0.0.1";
    /// <summary>
    /// 
    /// </summary>
    /// <param name="url"></param>
    /// <param name="headers"></param>
    /// <returns></returns>
    public static HttpResponseMessage Get(string url, Dictionary<string, string> headers)
    {
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Clear();
        foreach (var header in headers)
        {
            client.DefaultRequestHeaders.Add(header.Key, header.Value);
        }

        return client.GetAsync(url).Result;
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="url"></param>
    /// <param name="params"></param>
    /// <param name="headers"></param>
    /// <param name="timeout"></param>
    /// <returns></returns>
    public static string Post(string                     url,            Dictionary<string, string> @params,
                              Dictionary<string, string> headers = null, double                     timeout = 30)
    {
        using var client = new HttpClient();
        var content = new FormUrlEncodedContent(@params);
        if (headers != null)
        {
            client.DefaultRequestHeaders.Clear();
            foreach (var header in headers)
            {
                client.DefaultRequestHeaders.Add(header.Key, header.Value);
            }
        }

        client.Timeout = TimeSpan.FromSeconds(timeout);
        try
        {
            HttpResponseMessage response = client.PostAsync(url, content).Result;
            return response.StatusCode == HttpStatusCode.OK ? response.Content.ReadAsStringAsync().Result : "";
        }
        catch (Exception e)
        {
            LogService.LogErrorConcurrent(e.Message);
            LogService.LogErrorConcurrent(e.StackTrace);
        }

        return "";
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="url"></param>
    /// <param name="param"></param>
    /// <param name="method"></param>
    /// <returns></returns>
    public static string Request(string url, string param = "", string method = "get")
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; //TLS1.2=3702

        string result = "";
        HttpWebRequest req = WebRequest.Create(url) as HttpWebRequest;
        HttpWebResponse res = null;
        if (req == null) return result;
        req.Method = method;
        req.ContentType = @"application/octet-stream";
        req.UserAgent =
            @"Mozilla/5.0 (Windows NT 6.1; WOW64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/57.0.2987.133 Safari/537.36";
        byte[] postData = Encoding.GetEncoding("UTF-8").GetBytes(param);
        if (postData.Length > 0)
        {
            req.ContentLength = postData.Length;
            req.Timeout = 15000;
            Stream outputStream = req.GetRequestStream();
            outputStream.Write(postData, 0, postData.Length);
            outputStream.Flush();
            outputStream.Close();
            try
            {
                res = (HttpWebResponse)req.GetResponse();
                Stream InputStream = res.GetResponseStream();
                Encoding encoding = Encoding.GetEncoding("UTF-8");
                StreamReader sr = new StreamReader(InputStream, encoding);
                result = sr.ReadToEnd();
            }
            catch (Exception ex)
            {
                LogService.LogErrorConcurrent(ex.Message);
                return result;
            }
        }
        else
        {
            try
            {
                res = (HttpWebResponse)req.GetResponse();
                Stream InputStream = res.GetResponseStream();
                Encoding encoding = Encoding.GetEncoding("UTF-8");
                StreamReader sr = new StreamReader(InputStream, encoding);
                result = sr.ReadToEnd();
                sr.Close();
            }
            catch (Exception ex)
            {
                LogService.LogErrorConcurrent(ex.Message);
                return result;
            }
        }

        return result;
    }
    private const int MaxPendingRequests = 8;
    private const int MaxRequestBytes = 256 * 1024;

    internal static async Task ListenLoopAsync(HttpListener listener, Func<string, bool> authorize,
        Func<string, HttpListenerResponse, CancellationToken, Task> reader, CancellationToken stopping)
    {
        var pending = new List<Task>(MaxPendingRequests);
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync().ConfigureAwait(false);
                pending.RemoveAll(task => task.IsCompleted);
                if (pending.Count == MaxPendingRequests)
                {
                    try
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                        context.Response.Close();
                    }
                    catch (HttpListenerException) { }
                    catch (ObjectDisposedException) { }
                    continue;
                }

                pending.Add(HandleRequestAsync(context, authorize, reader, stopping));
            }
        }
        catch (HttpListenerException) when (stopping.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (stopping.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    private static async Task WriteJsonRpcErrorAsync(
        HttpListenerResponse response, HttpStatusCode status, int code, string message, CancellationToken token)
    {
        string json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = (object)null, error = new { code, message } });
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode = (int)status;
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
    }

    private static async Task HandleRequestAsync(HttpListenerContext context, Func<string, bool> authorize,
        Func<string, HttpListenerResponse, CancellationToken, Task> reader, CancellationToken stopping)
    {
        var request = context.Request;
        var response = context.Response;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var abort = deadline.Token.Register(() =>
        {
            try { response.Abort(); }
            catch (ObjectDisposedException) { }
            catch (HttpListenerException) { }
        });
        try
        {
            if (request.Headers["Origin"] != null || request.Url?.Host is not (LocalHost or "localhost")
                || request.RemoteEndPoint == null || !IPAddress.IsLoopback(request.RemoteEndPoint.Address))
            {
                response.StatusCode = (int)HttpStatusCode.Forbidden;
                return;
            }
            if (!authorize(request.Headers["Authorization"]))
            {
                response.StatusCode = (int)HttpStatusCode.Unauthorized;
                response.Headers["WWW-Authenticate"] = "Bearer";
                return;
            }
            if (request.HttpMethod != "POST")
            {
                response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
                response.Headers["Allow"] = "POST";
                return;
            }
            if (request.ContentLength64 > MaxRequestBytes)
            {
                response.StatusCode = (int)HttpStatusCode.RequestEntityTooLarge;
                return;
            }

            using var body = new MemoryStream();
            var buffer = new byte[8192];
            int size;
            while ((size = await request.InputStream.ReadAsync(buffer, 0, buffer.Length, deadline.Token)
                       .ConfigureAwait(false)) > 0)
            {
                if (body.Length + size > MaxRequestBytes)
                {
                    response.StatusCode = (int)HttpStatusCode.RequestEntityTooLarge;
                    return;
                }
                body.Write(buffer, 0, size);
            }

            await reader(Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length), response, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (Exception) when (deadline.IsCancellationRequested) { }
        catch (JsonException)
        {
            try { await WriteJsonRpcErrorAsync(response, HttpStatusCode.BadRequest, -32700, "Parse error", deadline.Token).ConfigureAwait(false); }
            catch { }
        }
        catch (Exception ex)
        {
            LogService.LogErrorConcurrent($"HTTP Request error: {ex.Message}");
            try { await WriteJsonRpcErrorAsync(response, HttpStatusCode.InternalServerError, -32603, "Internal error", deadline.Token).ConfigureAwait(false); }
            catch { }
        }
        finally
        {
            try { response.Close(); } catch { }
        }
    }
}
