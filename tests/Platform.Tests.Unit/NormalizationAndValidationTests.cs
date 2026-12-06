using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Platform.Contracts;
using Platform.Core;
using Xunit;

namespace Platform.Tests.Unit;

public sealed class NormalizationAndValidationTests
{
    [Fact]
    public void NormalizeType_TrimsLowercasesAndValidatesSlug()
    {
        Assert.True(Normalization.TryNormalizeType("  ASN_Network:v1 ", out var norm, out var err));
        Assert.Null(err);
        Assert.Equal("asn_network:v1", norm);

        Assert.False(Normalization.TryNormalizeType("Invalid Type!", out _, out _));
        Assert.False(Normalization.TryNormalizeType("", out _, out _));
    }

    [Fact]
    public void NormalizeSemanticKey_AppliesTrimAndUnicodeNfcWithoutCaseFolding()
    {
        // "e\u0301" (NFD) must normalize to "\u00e9" (NFC), preserving case and internal spaces
        var nfd = "  Cable_e\u0301clair  Alpha  ";
        Assert.True(Normalization.TryNormalizeSemanticKey(nfd, out var norm, out var err));
        Assert.Null(err);
        Assert.Equal("Cable_\u00e9clair  Alpha", norm);
        Assert.NotEqual("cable_\u00e9clair  alpha", norm);
    }

    [Fact]
    public void NormalizeTags_DeduplicatesAndLowercases()
    {
        Assert.True(Normalization.TryNormalizeTags([" BGP ", "bgp", "OONI/2026"], out var tags, out var err));
        Assert.Null(err);
        Assert.Equal(["bgp", "ooni/2026"], tags);
    }

    [Theory]
    [InlineData("https://ooni.org/api/v1/measurements", true)]
    [InlineData("http://127.0.0.1:8080/secret", false)]
    [InlineData("http://169.254.169.254/latest/meta-data/", false)]
    [InlineData("http://10.0.0.5/internal", false)]
    [InlineData("http://localhost:5432/", false)]
    [InlineData("http://keycloak.internal/admin", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("javascript:alert(1)", false)]
    public void ValidateSourceUri_RejectsSsrfAndUnsafeSchemes(string uri, bool expectedValid)
    {
        var ok = Normalization.TryValidateSourceUri(uri, out _, out _);
        Assert.Equal(expectedValid, ok);
    }

    [Fact]
    public void IfMatchParsing_SupportsWeakQuotedAndRevPrefixes()
    {
        Assert.True(RequestValidation.TryParseIfMatch("\"rev-4\"", out var rev1));
        Assert.Equal(4, rev1);
        Assert.True(RequestValidation.TryParseIfMatch("W/\"rev-12\"", out var rev2));
        Assert.Equal(12, rev2);
        Assert.True(RequestValidation.TryParseIfMatch("rev-7", out var rev3));
        Assert.Equal(7, rev3);
        Assert.False(RequestValidation.TryParseIfMatch("\"rev-0\"", out _));
        Assert.False(RequestValidation.TryParseIfMatch("", out _));
    }

    [Fact]
    public void OpaqueCursor_RoundTripsTimestampIdAndChangeSeq()
    {
        var ts = new DateTimeOffset(2026, 11, 29, 12, 30, 0, TimeSpan.Zero);
        var id = Guid.CreateVersion7(ts);
        var c1 = OpaqueCursor.EncodeTimestampId(ts, id);
        Assert.True(OpaqueCursor.TryDecodeTimestampId(c1, out var decodedTs, out var decodedId));
        Assert.Equal(ts, decodedTs);
        Assert.Equal(id, decodedId);

        var c2 = OpaqueCursor.EncodeChangeSeq(42);
        Assert.True(OpaqueCursor.TryDecodeChangeSeq(c2, out var seq));
        Assert.Equal(42, seq);

        Assert.False(OpaqueCursor.TryDecodeTimestampId("not-valid-base64!", out _, out _));
        Assert.False(OpaqueCursor.TryDecodeChangeSeq("seq:-1", out _));
    }

    [Fact]
    public void AssessmentValidation_EnforcesZeroToOneRange()
    {
        var targetId = Guid.CreateVersion7();
        Assert.Null(RequestValidation.ValidateUpsertAssessment(new UpsertAssessmentRequest(targetId, 0.0, null, null), out _));
        Assert.Null(RequestValidation.ValidateUpsertAssessment(new UpsertAssessmentRequest(targetId, 1.0, "solid", null), out _));
        Assert.NotNull(RequestValidation.ValidateUpsertAssessment(new UpsertAssessmentRequest(targetId, -0.01, null, null), out _));
        Assert.NotNull(RequestValidation.ValidateUpsertAssessment(new UpsertAssessmentRequest(targetId, 1.01, null, null), out _));
        Assert.NotNull(RequestValidation.ValidateUpsertAssessment(new UpsertAssessmentRequest(targetId, double.NaN, null, null), out _));
    }

    [Fact]
    public void PropertyFilter_RejectsSqlInjectionCharacters()
    {
        Assert.True(RequestValidation.TryParsePropertyFilter("country_code=US", out var k, out var v, out _));
        Assert.Equal("country_code", k);
        Assert.Equal("US", v);

        Assert.False(RequestValidation.TryParsePropertyFilter("a' OR 1=1--=x", out _, out _, out _));
    }

    [Fact]
    public void MissionValidation_ValidatesCreateAndPartialUpdateRules()
    {
        var createReq = new CreateMissionRequest(
            "  BGP Route Leak Observatory ",
            "Monitor public BGP leaks.",
            "Public RIBs and RIS data.",
            "No private PII or active probing.",
            "Attach RIPEstat or RouteViews URIs.",
            ["BGP", "bgp", "Routing"]);
        var createErrs = RequestValidation.ValidateCreateMission(
            createReq, out var title, out _, out _, out _, out _, out var tags);
        Assert.Null(createErrs);
        Assert.Equal("BGP Route Leak Observatory", title);
        Assert.Equal(["bgp", "routing"], tags);

        var badCreate = RequestValidation.ValidateCreateMission(
            new CreateMissionRequest("", "stmt", "scope", "bounds", "ev"),
            out _, out _, out _, out _, out _, out _);
        Assert.NotNull(badCreate);
        Assert.True(badCreate!.ContainsKey("title"));

        var validPatch = RequestValidation.ValidateUpdateMission(
            new UpdateMissionRequest(Boundaries: "Updated boundaries", Status: "INACTIVE"),
            out _, out _, out _, out var updBounds, out _, out _, out var normStatus);
        Assert.Null(validPatch);
        Assert.Equal("Updated boundaries", updBounds);
        Assert.Equal("inactive", normStatus);

        var badStatusPatch = RequestValidation.ValidateUpdateMission(
            new UpdateMissionRequest(Status: "archived"),
            out _, out _, out _, out _, out _, out _, out _);
        Assert.NotNull(badStatusPatch);
        Assert.True(badStatusPatch!.ContainsKey("status"));

        var emptyPatch = RequestValidation.ValidateUpdateMission(
            new UpdateMissionRequest(),
            out _, out _, out _, out _, out _, out _, out _);
        Assert.NotNull(emptyPatch);

        Assert.True(createReq.AllowIndexing);
        var allowIndexingPatch = new UpdateMissionRequest(AllowIndexing: false);
        Assert.Null(RequestValidation.ValidateUpdateMission(
            allowIndexingPatch,
            out _, out _, out _, out _, out _, out _, out _));
        Assert.Empty(allowIndexingPatch.Validate(new ValidationContext(allowIndexingPatch)));
    }

    [Fact]
    public void PublicHttpUriAttribute_ValidatesPublicHttpUrisAndAllowsNull()
    {
        var attr = new PublicHttpUriAttribute();
        var ctx = new ValidationContext(new object()) { DisplayName = "sourceUri", MemberName = "sourceUri" };

        Assert.Equal(ValidationResult.Success, attr.GetValidationResult(null, ctx));
        Assert.Equal(ValidationResult.Success, attr.GetValidationResult("https://ooni.org/api/v1/measurements", ctx));
        Assert.Equal(ValidationResult.Success, attr.GetValidationResult("http://example.com/path?x=1", ctx));

        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("", ctx));
        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("   ", ctx));
        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("/relative/path", ctx));
        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("ftp://example.com/file", ctx));
        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("file:///etc/passwd", ctx));
        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("javascript:alert(1)", ctx));
        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("http://localhost:8080/", ctx));
        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("http://127.0.0.1/admin", ctx));
        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("http://10.0.0.1/secret", ctx));
        Assert.NotEqual(ValidationResult.Success, attr.GetValidationResult("https://example.com/" + new string('a', 2048), ctx));
    }
}
