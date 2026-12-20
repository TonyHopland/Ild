using ILD.Core.Services.Remote;

namespace ILD.Tests;

public class PrArtifactReferencesTests
{
    private const string Ref = "/api/v1/workitems/wi-1/attachments/11111111-1111-1111-1111-111111111111";

    [Fact]
    public void A_placeholder_with_dollar_signs_is_used_literally()
    {
        var result = PrArtifactReferences.ReplaceReference($"before ![shot]({Ref}) after", Ref, "_(image $0 and $1 and $$ could not be uploaded)_");

        Assert.Equal("before _(image $0 and $1 and $$ could not be uploaded)_ after", result);
    }

    [Fact]
    public void Only_images_that_point_at_the_reference_are_replaced()
    {
        var other = "/api/v1/workitems/wi-1/attachments/22222222-2222-2222-2222-222222222222";

        var result = PrArtifactReferences.ReplaceReference($"![a]({Ref}) ![b]({other})", Ref, "X");

        Assert.Equal($"X ![b]({other})", result);
    }
    [Theory]
    [InlineData("[full size]({0})")]
    [InlineData("![a]({0} \"a title\")")]
    [InlineData("[![a]({0})]({0})")]
    [InlineData("{0}")]
    public void Every_form_of_a_reference_is_replaced(string form)
    {
        var result = PrArtifactReferences.ReplaceReference($"before {string.Format(form, Ref)} after", Ref, "X");

        Assert.Equal("before X after", result);
    }

    [Fact]
    public void A_bare_path_is_not_taken_from_the_tail_of_its_absolute_url()
    {
        var url = "https://ild.example" + Ref;

        var result = PrArtifactReferences.ReplaceReference($"{url} and {Ref}", Ref, "X");

        Assert.Equal($"{url} and X", result);
    }

    [Fact]
    public void An_absolute_url_is_one_reference_whole()
    {
        var url = "https://ild.example:8080/api/v1/workitems/wi-1/attachments/11111111-1111-1111-1111-111111111111";

        var found = Assert.Single(PrArtifactReferences.In($"![a]({url}) and ![b]({Ref})"), f => f.Reference == url);

        Assert.Equal("wi-1", found.WorkItemId);
        Assert.Equal(2, PrArtifactReferences.In($"![a]({url}) and ![b]({Ref})").Count);
    }
}
