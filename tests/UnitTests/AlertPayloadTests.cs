using NinjaTrader.NinjaScript.AddOns;
using Xunit;

namespace WebhookBridge.Tests
{
    /// <summary>
    /// Webhook payload parsing. The parser accepts two field vocabularies because signal
    /// sources that cannot be edited send their own names for the same values.
    /// </summary>
    public class AlertPayloadTests
    {
        [Fact]
        public void Parses_the_native_field_names()
        {
            var p = BridgeAlertPayload.Parse(
                "{\"type\":\"entry\",\"symbol\":\"MNQ\",\"side\":\"SELL\",\"entry\":21450.75,\"sl\":21480.75," +
                "\"tp\":21420.5,\"qty\":0,\"rr\":1.2,\"pointvalue\":2,\"trend\":\"Ranging\"," +
                "\"source\":\"Example_v1\",\"secret\":\"s3cret\",\"sessionFiltered\":\"true\"}");

            Assert.Equal("entry", p.Type);
            Assert.Equal("MNQ", p.Symbol);
            Assert.Equal("SELL", p.Side);
            Assert.Equal(21450.75, p.Entry);
            Assert.Equal(21480.75, p.Sl);
            Assert.Equal(21420.5, p.Tp);
            Assert.Equal(0, p.Qty);
            Assert.Equal(2.0, p.PointValue);
            Assert.Equal("Ranging", p.Trend);
            Assert.Equal("Example_v1", p.Source);
            Assert.Equal("s3cret", p.Secret);
            Assert.True(p.SessionFiltered);
        }

        [Fact]
        public void Parses_the_alternative_field_names_and_quoted_numbers()
        {
            var p = BridgeAlertPayload.Parse(
                "{\"ticker\":\"MES1!\",\"action\":\"buy\",\"qty\":\"2\",\"price\":\"5432.50\"," +
                "\"stop_loss\":\"5420.00\",\"take_profit\":\"5445.00\",\"custom1\":\"Other_v1\",\"custom2\":\"pw\"}");

            Assert.Equal("entry", p.Type);       // type defaults to an entry signal
            Assert.Equal("MES", p.Symbol);       // continuous-contract suffix stripped
            Assert.Equal("BUY", p.Side);
            Assert.Equal(5432.50, p.Entry);
            Assert.Equal(5420.00, p.Sl);
            Assert.Equal(5445.00, p.Tp);
            Assert.Equal(2, p.Qty);
            Assert.Equal("Other_v1", p.Source);
            Assert.Equal("pw", p.Secret);
            Assert.False(p.SessionFiltered);
        }

        [Theory]
        [InlineData("MNQ", "MNQ")]
        [InlineData("MNQ1!", "MNQ")]
        [InlineData("MYM2!", "MYM")]
        [InlineData("M2K1!", "M2K")]   // only trailing digits are stripped, not the 2 inside the root
        public void Symbols_are_normalised_to_the_instrument_root(string sent, string expected)
        {
            Assert.Equal(expected, BridgeAlertPayload.Parse("{\"symbol\":\"" + sent + "\"}").Symbol);
        }

        [Theory]
        [InlineData("sell", "SELL")]
        [InlineData("SHORT", "SELL")]
        [InlineData("buy", "BUY")]
        [InlineData("long", "BUY")]
        public void Side_is_normalised(string sent, string expected)
        {
            Assert.Equal(expected, BridgeAlertPayload.Parse("{\"side\":\"" + sent + "\"}").Side);
        }

        [Fact]
        public void An_unresolved_template_placeholder_reads_as_zero_not_as_garbage()
        {
            // If the alert template fails to substitute a value, TradingView sends the placeholder text.
            // Zero is the bridge's "no price supplied" signal, which triggers the ATR fallback.
            var p = BridgeAlertPayload.Parse("{\"symbol\":\"MNQ\",\"sl\":\"{{plot('Stop')}}\",\"tp\":\"{{plot('Target')}}\"}");
            Assert.Equal(0, p.Sl);
            Assert.Equal(0, p.Tp);
        }

        [Fact]
        public void Negative_and_decimal_numbers_parse_with_the_invariant_culture()
        {
            var p = BridgeAlertPayload.Parse("{\"entry\":-12.5,\"sl\":\"0.005\"}");
            Assert.Equal(-12.5, p.Entry);
            Assert.Equal(0.005, p.Sl);
        }

        [Fact]
        public void Command_payloads_expose_the_command_and_its_value()
        {
            var p = BridgeAlertPayload.Parse("{\"type\":\"cmd\",\"cmd\":\"mode\",\"value\":\"auto\"}");
            Assert.Equal("cmd", p.Type);
            Assert.Equal("mode", p.Cmd);
            Assert.Equal("auto", p.Value);
        }

        [Fact]
        public void Missing_fields_are_null_or_zero_and_never_throw()
        {
            var p = BridgeAlertPayload.Parse("{}");
            Assert.Null(p.Symbol);
            Assert.Null(p.Source);
            Assert.Null(p.Secret);
            Assert.Equal(0, p.Entry);
            Assert.Equal("BUY", p.Side);   // documented default
        }

        [Fact]
        public void Secrets_are_masked_before_a_body_is_logged()
        {
            string masked = BridgeAlertPayload.MaskSecrets(
                "{\"symbol\":\"MNQ\",\"secret\":\"s3cret\",\"custom2\" : \"pw\",\"source\":\"Example_v1\"}");

            Assert.DoesNotContain("s3cret", masked);
            Assert.DoesNotContain("\"pw\"", masked);
            Assert.Contains("\"secret\":\"***\"", masked);
            Assert.Contains("\"symbol\":\"MNQ\"", masked);          // everything else is untouched
            Assert.Contains("\"source\":\"Example_v1\"", masked);
        }

        [Theory]
        [InlineData("s3cret", "s3cret", true)]
        [InlineData("s3creT", "s3cret", false)]   // same length, last character differs
        [InlineData("s3cr",   "s3cret", false)]   // a prefix of the secret
        [InlineData("s3cret!", "s3cret", false)]  // the secret plus extra characters
        [InlineData("",       "s3cret", false)]
        [InlineData(null,     "s3cret", false)]   // payload sent no secret
        [InlineData("s3cret", null,     false)]
        public void Secret_comparison_matches_only_the_exact_secret(string supplied, string expected, bool matches)
        {
            Assert.Equal(matches, BridgeAlertPayload.SecretMatches(supplied, expected));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not json at all")]
        public void Masking_leaves_a_body_without_a_secret_unchanged(string body)
        {
            Assert.Equal(body, BridgeAlertPayload.MaskSecrets(body));
        }
    }
}
