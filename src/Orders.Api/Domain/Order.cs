namespace Orders.Api.Domain
{
    public class Order
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public Guid ProductId { get; set; }
        public decimal Price { get; set; }
    }
}
