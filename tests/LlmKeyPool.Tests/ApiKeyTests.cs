namespace LlmKeyPool.Tests;

public class ApiKeyTests
{
    private const string Secret = "AIzaSyD-ThisIsNotARealKey-000000000000";

    [Fact]
    public void A_fingerprint_is_stable_across_instances()
    {
        Assert.Equal(new ApiKey(Secret).Id, new ApiKey(Secret).Id);
    }

    [Fact]
    public void A_fingerprint_exposes_only_the_provider_prefix()
    {
        var id = new ApiKey(Secret).Id;

        Assert.StartsWith("AIza", id, StringComparison.Ordinal);
        Assert.DoesNotContain("ThisIsNotARealKey", id, StringComparison.Ordinal);
        Assert.True(id.Length < 20);
    }

    [Fact]
    public void A_short_value_contributes_no_prefix_at_all()
    {
        Assert.DoesNotContain("~", new ApiKey("abc123").Id, StringComparison.Ordinal);
    }

    [Fact]
    public void Printing_a_key_never_reveals_the_secret()
    {
        var text = new ApiKey(Secret).ToString();

        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.Contains("ApiKey(", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Whitespace_around_a_configured_key_is_ignored()
    {
        Assert.Equal(new ApiKey(Secret).Id, new ApiKey($"  {Secret}\n").Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_value_is_rejected(string value)
    {
        Assert.Throws<ArgumentException>(() => new ApiKey(value));
    }

    [Fact]
    public void An_explicit_id_overrides_the_fingerprint()
    {
        Assert.Equal("prod-eu", new ApiKey(Secret, "prod-eu").Id);
    }

    [Fact]
    public void Keys_compare_by_identity_not_by_reference()
    {
        Assert.Equal(new ApiKey(Secret), new ApiKey(Secret));
        Assert.NotEqual(new ApiKey(Secret), new ApiKey(Secret + "x"));
    }
}

public class ApiKeyParserTests
{
    [Theory]
    [InlineData("a,b,c")]
    [InlineData("a\nb\nc")]
    [InlineData("a;b;c")]
    [InlineData("a, b,\n c ;")]
    [InlineData("a\r\nb\r\nc")]
    public void Every_delimiter_configuration_uses_is_accepted(string input)
    {
        Assert.Equal(["a", "b", "c"], ApiKeyParser.Parse(input));
    }

    [Fact]
    public void Duplicates_are_dropped()
    {
        Assert.Equal(["a", "b"], ApiKeyParser.Parse("a,b,a"));
    }

    [Fact]
    public void Surrounding_quotes_are_stripped()
    {
        Assert.Equal(["a", "b"], ApiKeyParser.Parse("\"a\",'b'"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ,  ; ")]
    public void An_empty_input_yields_nothing(string? input)
    {
        Assert.Empty(ApiKeyParser.Parse(input));
    }
}
