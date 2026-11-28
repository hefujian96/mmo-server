using DotNetty.Codecs.Http;
using Framework.Core.Utils;
using Game.Entries.Modules;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Game.Entries.HttpControllers
{
    [HttpController]
    class HttpGameController
    {
        [HttpRequestMapping("/test")]
        public string DoTestAction(IHttpRequest request) {
            // Do something
            // end

            return "DoTestAction";
        }

        [HttpRequestMapping("/Login")]
        public string DoLoginAction(IHttpRequest request)
        {
            // Do something
            // end

            return "DoLoginAction";
        }

        [HttpRequestMapping("/PullingServerZone")]
        public string DoPullServerZoneAction(IHttpRequest request) {
            return HttpServerZoneModule.Instance.HandlePullServerZoneAction();
        }
    }
}
