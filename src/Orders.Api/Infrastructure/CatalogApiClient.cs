using System.Net;
using System.Net.Http.Json;

namespace Orders.Api.Infrastructure
{
    public record ProductDto(Guid Id, Guid TenantId, string Name, decimal Price);

    public class CatalogApiClient
    {
        private readonly HttpClient _httpClient;

        public CatalogApiClient(HttpClient httpClient)
        {
            _httpClient = httpClient;
        }

        public async Task<ProductDto?> GetProductAsync(Guid productId, string authorizationHeaderValue)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/products/{productId}");
            request.Headers.TryAddWithoutValidation("Authorization", authorizationHeaderValue);

            var response = await _httpClient.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<ProductDto>();
        }
    }
}
