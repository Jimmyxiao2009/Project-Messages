using System;
using System.Threading.Tasks;
using Windows.System;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Platform
{
    public sealed class UwpMegaBrowserLauncher : IMegaBrowserLauncher
    {
        public async Task<bool> LaunchAsync(Uri authorizationUri)
        {
            if (authorizationUri == null) throw new ArgumentNullException("authorizationUri");
            return await Launcher.LaunchUriAsync(authorizationUri);
        }
    }
}
