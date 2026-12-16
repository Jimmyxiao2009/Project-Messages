using System;
using System.Threading.Tasks;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Ui.Pages
{
    public sealed class MegaAccountPage : DetailPage
    {
        protected override async Task BuildAsync()
        {
            Title("Mega 账号与分享", "互联");
            var settings = W.Settings.Mega ?? new MegaSettings();

            Text("Mega 集成默认关闭。连接后只读取账号基本信息；不会上传 AI 会话、提示词、附件、模型密钥、角色或工具调用。", true);
            var enabled = Toggle("启用 Mega 集成", settings.Enabled, "关闭时保留原有言枢功能，不发起 Mega 请求。");
            var baseUrl = Field("Mega 服务地址", MegaAccountOptions.NormalizeBaseUrl(settings.BaseUrl));
            baseUrl.PlaceholderText = MegaAccountOptions.ProductionBaseUrl;
            var clientId = Field("公共客户端 ID", settings.ClientId);
            clientId.PlaceholderText = "服务端登记的 Messages client_id";
            Text("授权回调固定为 megamessages://oauth/callback，必须与登记值完全一致。", true);

            var client = S.CreateMegaAccountClient();
            bool hasTokens = await client.HasTokensAsync();
            var state = Text(hasTokens ? "状态：已保存 Mega 授权" : "状态：未连接 Mega", true);

            Func<Task> save = async delegate
            {
                var normalizedBaseUrl = MegaAccountOptions.NormalizeBaseUrl(baseUrl.Text);
                if (enabled.IsOn)
                {
                    new MegaAccountOptions
                    {
                        BaseUrl = normalizedBaseUrl,
                        ClientId = clientId.Text.Trim()
                    }.Validate();
                }

                settings.Enabled = enabled.IsOn;
                settings.BaseUrl = normalizedBaseUrl;
                baseUrl.Text = normalizedBaseUrl;
                settings.ClientId = clientId.Text.Trim();
                W.Settings.Mega = settings;
                await W.SaveSettingsAsync();
            };
            Save(save);

            Row("连接 Mega 账号", "系统浏览器 + PKCE S256", async delegate
            {
                if (!enabled.IsOn) throw new InvalidOperationException("请先启用 Mega 集成。");
                await save();
                var account = S.CreateMegaAccountClient();
                await account.LaunchAuthorizationAsync(Lifetime.Token);
                state.Text = "状态：等待系统浏览器授权返回";
                Status.Text = "已打开系统浏览器。授权完成后会返回言枢。";
            }, "\uE774");

            Row("读取账号信息", "只读取 subject、app_id、consent_id、scope", async delegate
            {
                if (!W.Settings.Mega.Enabled) throw new InvalidOperationException("请先启用 Mega 集成。");
                var account = S.CreateMegaAccountClient();
                var info = await account.GetUserInfoAsync(Lifetime.Token);
                state.Text = "状态：已连接 " + (info.AppId ?? "");
                Status.Text = "scope：" + (info.Scope ?? "");
            }, "\uE946");

            Row("撤销并断开", "清除本机令牌并请求服务端撤销", async delegate
            {
                var account = S.CreateMegaAccountClient();
                await account.RevokeAsync(Lifetime.Token);
                state.Text = "状态：未连接 Mega";
                Status.Text = "Mega 授权已撤销，本机令牌已清除。";
            }, "\uE8D7");

            Row("系统分享", "只分享固定状态文本，不读取当前会话", async delegate
            {
                if (!W.Settings.Mega.Enabled) throw new InvalidOperationException("请先启用 Mega 集成。");
                await S.MegaShare.ShareStatusAsync();
            }, "\uE70A");
        }
    }
}
