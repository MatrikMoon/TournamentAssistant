using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using System;
using TournamentAssistantServer.ASP.Filters;
using TournamentAssistantServer.Downloads;

namespace TournamentAssistantServer.ASP.Attributes
{
    // Lets a request through only with the build pipeline's upload key, see RequireUploadKeyFilter
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public class RequireUploadKey : Attribute, IFilterFactory
    {
        public bool IsReusable => false;

        public IFilterMetadata CreateInstance(IServiceProvider serviceProvider) =>
            new RequireUploadKeyFilter(serviceProvider.GetRequiredService<DownloadService>());
    }
}
