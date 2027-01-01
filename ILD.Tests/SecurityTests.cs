using System.Security.Cryptography;
using System.Text;
using ILD.Api.Configuration;

namespace ILD.Tests;

public class CorsConfigurationTests
{
    [Fact]
    public void ParseAllowedOrigins_uses_defaults_when_env_is_empty()
    {
        var origins = CorsConfiguration.ParseAllowedOrigins(null);
        Assert.Contains("http://localhost:3000", origins);
        Assert.Contains("http://localhost:5173", origins);
    }

    [Fact]
    public void ParseAllowedOrigins_splits_csv_and_trims()
    {
        var origins = CorsConfiguration.ParseAllowedOrigins(" https://a.example , https://b.example ");
        Assert.Equal(new[] { "https://a.example", "https://b.example" }, origins);
    }

    [Fact]
    public void ParseAllowedOrigins_filters_empty_entries()
    {
        var origins = CorsConfiguration.ParseAllowedOrigins("https://a.example,, ,https://b.example");
        Assert.Equal(new[] { "https://a.example", "https://b.example" }, origins);
    }
}
