using HaloPsaMcp.Modules.Channel;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Hosting;

DotNetEnv.Env.TraversePath().Load();

if (args.Contains(ChannelHost.Flag)) {
    return await ChannelHost.RunAsync().ConfigureAwait(false);
}

var appConfig = AppConfig.LoadFromEnvironment();
var startedAt = DateTime.UtcNow;
var logFormat = (Environment.GetEnvironmentVariable("LOG_FORMAT") ?? "text").ToLowerInvariant();

return args.Contains("--http")
    ? await HttpHost.RunAsync(args, appConfig, startedAt, logFormat).ConfigureAwait(false)
    : await StdioHost.RunAsync(args, appConfig, startedAt, logFormat).ConfigureAwait(false);
