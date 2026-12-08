using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;

namespace TokenGenerator
{
    internal class Program
    {
        static void Main(string[] args)
        {

            var tenantIds = new[]
            {
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Guid.Parse("22222222-2222-2222-2222-222222222222"),
                Guid.Parse("33333333-3333-3333-3333-333333333333"),
            };


            var configuration = new ConfigurationBuilder().AddUserSecrets<Program>()
                .Build();

            var signingKey = configuration["Jwt:SigningKey"] ?? throw new InvalidOperationException("Signing key is not found");

            var key = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(signingKey));

            var credentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(key, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);

            var tokenHandler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();

            foreach (var tanantId in tenantIds)
            {
                var claim = new Claim("tenant_id", tanantId.ToString());

                var tokenDescriptor = new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
                {
                    Subject = new ClaimsIdentity(new[] { claim }),
                    Expires = DateTime.UtcNow.AddYears(5),
                    SigningCredentials = credentials
                };


                var token = tokenHandler.CreateToken(tokenDescriptor);
                var tokenString = tokenHandler.WriteToken(token);

                Console.WriteLine($"Tenant {tanantId}:");
                Console.WriteLine(tokenString);
                Console.WriteLine();
            }


        }
    }
}
