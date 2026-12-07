using System;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Platform
{
    /// <summary>只分享固定状态文本；不读取会话、提示词、附件、角色或工具调用。</summary>
    public sealed class MegaSystemShare
    {
        private readonly DataTransferManager _manager;

        public MegaSystemShare()
        {
            _manager = DataTransferManager.GetForCurrentView();
            _manager.DataRequested += OnDataRequested;
        }

        public Task ShareStatusAsync()
        {
            DataTransferManager.ShowShareUI();
            return Task.CompletedTask;
        }

        private void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
        {
            var data = args.Request.Data;
            data.Properties.Title = "言枢 Messages";
            data.SetText(MegaSharePayload.CreateStatusText());
        }
    }
}
