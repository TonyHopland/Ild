using ILD.Core.Services;

namespace ILD.Tests;

public class RepositoryAddressTests
{
    public static TheoryData<string?, string?> Addresses => new()
    {
        { "https://github.com/Owner/Repo.git", "github.com/owner/repo" },
        { "https://user:to%40ken@GitHub.com:443/owner/repo/?a=b#c", "github.com/owner/repo" },
        { "git@github.com:Owner/Repo.git", "github.com/owner/repo" },
        { "ssh://git@github.com/Owner/Repo", "github.com/owner/repo" },
        { "ssh://git@github.com:22/owner/repo.git/", "github.com/owner/repo" },
        { "ssh://git@forge.example:2222/owner/repo.git", "forge.example:2222/owner/repo" },
        { "http://forge.example:80/owner/repo", "forge.example/owner/repo" },
        { "http://forge.example:443/owner/repo", "forge.example:443/owner/repo" },
        { "https://forge.example:3000/sub/path/owner/repo.git", "forge.example:3000/sub/path/owner/repo" },
        { "http://[::1]:3000/owner/repo", "[::1]:3000/owner/repo" },
        { "https://[2001:db8::10]/owner/repo.git", "[2001:db8::10]/owner/repo" },
        { "git@[2001:db8::10]:owner/repo.git", "[2001:db8::10]/owner/repo" },
        { "http://g:3000/owner/repo", "g:3000/owner/repo" },
        { "alice:secret@github.com/owner/repo", "github.com/owner/repo" },
        { "alice@example.com:s#cret@github.com/owner/repo", "github.com/owner/repo" },
        { "git@forge.example:2024/repo.git", "forge.example/2024/repo" },
        { "https://forge.example/owner/C%23%20100%25%3f%2Fx.git", "forge.example/owner/c%23 100%25%3f%2fx" },
        { "https://dev.azure.com/Org/My%20Project/_git/My%20Repo", "dev.azure.com/org/my project/my repo" },
        { "https://org@dev.azure.com/org/project/_git/repo", "dev.azure.com/org/project/repo" },
        { "https://dev.azure.com/org/_git/repo", "dev.azure.com/org/repo/repo" },
        { "https://contoso.visualstudio.com/Project/_git/repo", "dev.azure.com/contoso/project/repo" },
        { "https://contoso.visualstudio.com/DefaultCollection/Project/_git/repo", "dev.azure.com/contoso/project/repo" },
        { "https://contoso.visualstudio.com/_git/repo", "dev.azure.com/contoso/repo/repo" },
        { "https://dev.azure.com/org/_git/_git/repo", "dev.azure.com/org/_git/_git/repo" },
        { "git@ssh.dev.azure.com:v3/org/Project/repo", "dev.azure.com/org/project/repo" },
        { "contoso@vs-ssh.visualstudio.com:v3/contoso/Project/repo", "dev.azure.com/contoso/project/repo" },
        { null, null },
        { " ", null },
        { "https://github.com", null },
        { "https://github.com/.git", null },
        { "not a url", null },
        { "file:///srv/git/repo.git", null },
        { "/srv/git/repo.git", null },
        { "../repo", null },
        { @"C:\git\repo", null },
        { "C:/git/repo", null },
        { "https://forge.example/owner/re%00po", null },
    };

    [Theory]
    [MemberData(nameof(Addresses))]
    public void One_repository_has_one_address_however_it_is_written_and_an_address_gives_itself(string? url, string? address)
    {
        Assert.Equal(address, RepositoryAddress.Normalize(url));
        Assert.Equal(address, RepositoryAddress.Normalize(address));
    }

    [Fact]
    public void An_address_over_the_maximum_length_is_none()
    {
        var longest = "forge.example/" + new string('a', RepositoryAddress.MaxLength - "forge.example/".Length);

        Assert.Equal(longest, RepositoryAddress.Normalize(longest));
        Assert.Null(RepositoryAddress.Normalize(longest + "a"));
    }
}
