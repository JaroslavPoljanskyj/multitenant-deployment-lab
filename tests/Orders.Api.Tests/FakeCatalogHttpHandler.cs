using System.Net;
using System.Text;

namespace Orders.Api.Tests
{
    public class FakeCatalogHttpHandler : HttpMessageHandler
    {
        public static readonly Guid ValidProductId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        public static readonly Guid ZeroPriceProductId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
        public static readonly Guid CatalogDownProductId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");
        public static readonly Guid MissingProductId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000004");

        public const decimal ValidProductPrice = 199.90m;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var productId = Guid.Parse(request.RequestUri!.Segments[^1]);

            if (productId == MissingProductId)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (productId == CatalogDownProductId)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            var price = productId == ZeroPriceProductId ? 0m : ValidProductPrice;
            var json = $$"""
                {"id":"{{productId}}","tenantId":"11111111-1111-1111-1111-111111111111","name":"Test produkt","price":{{price.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}
                """;

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }
}
