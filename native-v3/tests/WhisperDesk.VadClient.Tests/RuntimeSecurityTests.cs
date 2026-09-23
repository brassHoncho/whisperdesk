using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class RuntimeSecurityTests
{
    private static readonly SecurityIdentifier User = new("S-1-5-21-111-222-333-1001");
    [Theory]
    [InlineData("GW", false)][InlineData("GA", false)][InlineData("SD", false)]
    [InlineData("0x2", false)][InlineData("0x40", true)][InlineData("0x40000", true)][InlineData("WO", false)]
    public void BroadMutationPrincipalsAreRejectedIncludingGenericAndDeleteChild(string rights, bool directory)
    {
        var descriptor = new RawSecurityDescriptor($"O:{User.Value}D:P(A;;FA;;;{User.Value})(A;;{rights};;;BU)");
        Assert.Throws<IOException>(() => VadRuntimeSecurity.ValidateDescriptor(descriptor, User, directory));
    }
    [Theory]
    [InlineData(true)][InlineData(false)]
    public void InheritedOrAbsentDaclNeverAdmits(bool inherited)
    {
        var descriptor = new RawSecurityDescriptor(inherited ? $"O:{User.Value}D:(A;;FA;;;{User.Value})" : $"O:{User.Value}");
        Assert.Throws<IOException>(() => VadRuntimeSecurity.ValidateDescriptor(descriptor, User, true));
    }
    [Fact]
    public void UnsupportedObjectAceIsRejected()
    {
        var descriptor = new RawSecurityDescriptor($"O:{User.Value}D:P(OA;;FA;11111111-2222-3333-4444-555555555555;;{User.Value})");
        Assert.Throws<IOException>(() => VadRuntimeSecurity.ValidateDescriptor(descriptor, User, true));
    }
    [Fact]
    public void TrustedMutationAndPublicReadAreAccepted()
    {
        var descriptor = new RawSecurityDescriptor($"O:{User.Value}D:P(A;;FA;;;{User.Value})(A;;FA;;;SY)(A;;FA;;;BA)(A;;GR;;;BU)");
        VadRuntimeSecurity.ValidateDescriptor(descriptor, User, true);
    }
    [Fact]
    public void UntrustedOwnerIsRejectedEvenWithTrustedDacl()
    {
        var descriptor = new RawSecurityDescriptor($"O:BUD:P(A;;FA;;;{User.Value})");
        Assert.Throws<IOException>(() => VadRuntimeSecurity.ValidateDescriptor(descriptor, User, false));
    }
}
