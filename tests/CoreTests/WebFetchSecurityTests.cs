using System.Threading;
using System.Threading.Tasks;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class WebFetchSecurityTests
    {
        public static void Register()
        {
            Runner.Add("网页抓取", "本机与内网地址在发请求前被拒绝", delegate
            {
                var http = new FakeHttpTransport { NextBody = "<html>ok</html>" };
                var context = new ToolContext
                {
                    Http = http,
                    Search = new SearchSettings { AllowFetchPage = true }
                };
                var tool = new FetchPageTool();
                var local = tool.InvokeAsync("{\"url\":\"http://127.0.0.1/secret\"}", context, CancellationToken.None).GetAwaiter().GetResult();
                var privateIp = tool.InvokeAsync("{\"url\":\"http://192.168.1.1/secret\"}", context, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(!local.Ok && !privateIp.Ok, "内网请求失败");
                Check.EqualInt(0, http.Requests.Count, "没有发出 HTTP 请求");
            });

            Runner.Add("网页抓取", "公网抓取限制响应大小且不自动跟随重定向", delegate
            {
                var http = new FakeHttpTransport { NextBody = "<html><body>public</body></html>" };
                var context = new ToolContext
                {
                    Http = http,
                    Search = new SearchSettings { AllowFetchPage = true }
                };
                var result = new FetchPageTool().InvokeAsync("{\"url\":\"https://8.8.8.8/\"}", context, CancellationToken.None).GetAwaiter().GetResult();
                Check.True(result.Ok, "公网请求成功");
                Check.True(!http.Requests[0].FollowRedirects, "拒绝自动重定向");
                Check.EqualInt(4 * 1024 * 1024, http.Requests[0].MaxResponseBytes, "响应上限");
            });
        }
    }
}
