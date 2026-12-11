using System;
using System.Threading.Tasks;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Ui.Pages
{
    public sealed class ApiProbe
    {
        public ApiProfile Api;
        public string Key;
    }
    public sealed class ApiTestPage : DetailPage
    {
        protected override async Task BuildAsync()
        {
            var probe = Context.Item as ApiProbe;
            if (probe == null) throw new InvalidOperationException("没有要测试的模型配置。");
            Title("连接测试结果", probe.Api.Name);
            Text(new Uri(probe.Api.EffectiveUrl).Host, true);
            var list = await ModelCatalog.FetchAsync(S.Http, probe.Api, probe.Key, S.Log, Lifetime.Token);
            if (list.Ok) {
                Text("模型列表请求成功 · " + list.Models.Count + " 个模型");
                Text("服务器接受了本次模型列表请求。", true);
            } else Text("模型列表：" + list.Error);
            Section("最小消息请求");
            if (!string.IsNullOrEmpty(probe.Api.Model)) {
                var result = await ModelCatalog.TestConnectionDetailedAsync(S.Http, probe.Api, probe.Key, probe.Api.Model, S.Log, Lifetime.Token);
                if (S.ModelRequests != null) await S.ModelRequests.AppendAsync(result, Lifetime.Token);
                Text(result.Message);
                Text(result.Model + " · " + result.Provider + " · " + result.DurationMs + " ms · HTTP " + result.HttpRequests, true);
            } else Text("未选择默认模型。保存 Provider 并选择模型后，可以测试消息请求。");
            Text("此测试仅发送「回复 ok 即可」，不会包含工作区或会话内容。", true);
            Section("结构化输出探测");
            Text("此探测会额外发送一次最小 JSON Schema 请求，可能产生费用；不会包含工作区或会话内容。", true);
            Command("探测结构化输出", Windows.UI.Xaml.Controls.Symbol.Setting, async delegate {
                RequireIdle();
                if (string.IsNullOrEmpty(probe.Api.Model)) throw new InvalidOperationException("请先选择默认模型。");
                var probeResult = await ModelProbe.StructuredOutputAsync(S.Http, probe.Api, probe.Key, probe.Api.Model, S.Log, Lifetime.Token);
                if (S.ModelRequests != null) await S.ModelRequests.AppendAsync(new ModelRequestRecord
                {
                    At = DateTimeOffset.UtcNow,
                    RequestId = probeResult.RequestId,
                    Purpose = "structured_output_probe",
                    Ok = probeResult.Ok,
                    Model = probeResult.Model,
                    Provider = probeResult.Provider,
                    Host = probeResult.Host,
                    DurationMs = probeResult.DurationMs,
                    FirstTokenMs = probeResult.FirstTokenMs,
                    HttpRequests = probeResult.HttpRequests,
                    InputTokens = probeResult.InputTokens,
                    OutputTokens = probeResult.OutputTokens,
                    Estimated = probeResult.Estimated,
                    ErrorCode = probeResult.ErrorCode
                }, Lifetime.Token);
                Text(probeResult.Message, true);
                Text(probeResult.Model + " · " + probeResult.Provider + " · " + probeResult.DurationMs + " ms · HTTP " + probeResult.HttpRequests, true);
            }, true);
            Command("重新测试", Windows.UI.Xaml.Controls.Symbol.Refresh, BuildAsync);
        }
    }
}
