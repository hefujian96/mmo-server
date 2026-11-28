namespace Framework.Core.Net {
    
    using DotNetty.Codecs.Http;
    using DotNetty.Common.Utilities;
    using DotNetty.Transport.Channels;
    using System;

 

    sealed class HttpServerHandler : ChannelHandlerAdapter {


        private NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        public override void ChannelRead(IChannelHandlerContext ctx, object message) {
            if (message is IHttpRequest request)
            {
                try
                {
                    this.Process(ctx, request);
                }
                finally
                {
                    ReferenceCountUtil.Release(message);
                }
            }
            else
            {
                ctx.FireChannelRead(message);
            }
        }

        void Process(IChannelHandlerContext ctx, IHttpRequest request) {
            HttpRouteDispatcher.Instance.OnHttpRequrestProcess(ctx, request);
        }

        public override void ExceptionCaught(IChannelHandlerContext context, Exception exception) => context.CloseAsync();

        public override void ChannelReadComplete(IChannelHandlerContext context) => context.Flush();
    }
}

