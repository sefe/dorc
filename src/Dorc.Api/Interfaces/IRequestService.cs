using Dorc.ApiModel;
using System.Security.Claims;

namespace Dorc.Api.Interfaces
{
    public interface IRequestService
    {
        Task<RequestStatusDto> CreateRequestAsync(RequestDto request, ClaimsPrincipal user, CancellationToken cancellationToken = default);
        void CheckRequest(ref RequestDto request);
    }
}
