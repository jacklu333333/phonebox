using PhoneBox.Agent;
using Xunit;

public sealed class TrustedAddressesTests
{
    [Fact]
    public void BuiltInClassesAreStillAcceptedWithoutTrustedList()
    {
        // Private LAN ranges
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("10.0.0.1"), null));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("172.16.0.1"), null));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.168.1.1"), null));
        // Tailscale
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("100.64.0.1"), null));
        
        // Non-private addresses are rejected
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("8.8.8.8"), null));
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("1.1.1.1"), null));
    }

    [Fact]
    public void TrustedListAcceptsExactAddresses()
    {
        var trusted = new List<string> { "8.8.8.8", "1.1.1.1" };
        
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("8.8.8.8"), trusted));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("1.1.1.1"), trusted));
        
        // Other addresses not in the list are rejected
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("9.9.9.9"), trusted));
    }

    [Fact]
    public void TrustedListAcceptsCidrRanges()
    {
        var trusted = new List<string> { "203.0.113.0/24" };
        
        // Addresses in the range are accepted
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("203.0.113.1"), trusted));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("203.0.113.100"), trusted));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("203.0.113.255"), trusted));
        
        // Addresses outside the range are rejected
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("203.0.114.1"), trusted));
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.168.1.1"), trusted) == false); // 192.168 is built-in
    }

    [Fact]
    public void TrustedListAcceptsLargerCidrRanges()
    {
        var trusted = new List<string> { "10.0.0.0/8" };
        
        // Addresses in the range are accepted
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("10.1.2.3"), trusted));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("10.255.255.255"), trusted));
        
        // Addresses outside the range are rejected
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("11.0.0.1"), trusted));
    }

    [Fact]
    public void TrustedListAcceptsSmallCidrRanges()
    {
        var trusted = new List<string> { "192.0.2.0/30" };
        
        // Addresses in the range are accepted
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.0.2.0"), trusted));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.0.2.1"), trusted));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.0.2.2"), trusted));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.0.2.3"), trusted));
        
        // Addresses outside the range are rejected
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.0.2.4"), trusted));
    }

    [Fact]
    public void MalformedEntriesAreIgnoredAndNeverTrusted()
    {
        var trusted = new List<string> { "invalid", "203.0.113.0/999", "203.0.113.0/-1", "not-an-ip", "" };
        
        // Malformed entries don't crash, they're just ignored
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("8.8.8.8"), trusted));
        
        // But built-in classes still work
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.168.1.1"), trusted));
    }

    [Fact]
    public void TrustedListWorksWithEmptyList()
    {
        var trusted = new List<string>();
        
        // Empty list: only built-in classes work
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.168.1.1"), trusted));
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("8.8.8.8"), trusted));
    }

    [Fact]
    public void NormalizeExtraHostsUsesTrustedList()
    {
        var trusted = new List<string> { "203.0.113.0/24" };
        
        // Extra hosts in the trusted range are accepted
        var hosts = Lan.NormalizeExtraHosts(["203.0.113.10", "8.8.8.8"], trusted);
        Assert.Contains("203.0.113.10", hosts);
        Assert.DoesNotContain("8.8.8.8", hosts);
        
        // Built-in classes are still accepted
        hosts = Lan.NormalizeExtraHosts(["192.168.1.100", "203.0.113.50"], trusted);
        Assert.Contains("192.168.1.100", hosts);
        Assert.Contains("203.0.113.50", hosts);
    }

    [Fact]
    public void MergeAddressesUsesTrustedList()
    {
        var trusted = new List<string> { "203.0.113.0/24" };
        
        var lan = new List<string> { "192.168.1.10" };
        var tailscale = new List<string> { "100.64.0.1" };
        var extras = new List<string> { "203.0.113.50", "8.8.8.8" };
        
        var merged = Lan.MergeAddresses(lan, tailscale, extras, trusted);
        
        // Trusted extra is included
        Assert.Contains("203.0.113.50", merged);
        // Untrusted extra is excluded
        Assert.DoesNotContain("8.8.8.8", merged);
        // Detected addresses are included
        Assert.Contains("192.168.1.10", merged);
        Assert.Contains("100.64.0.1", merged);
    }

    [Fact]
    public void CidrParsingHandlesEdgeCases()
    {
        var trusted = new List<string> { "0.0.0.0/0" };
        
        // /0 matches everything
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("8.8.8.8"), trusted));
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("1.1.1.1"), trusted));
    }

    [Fact]
    public void CidrParsingHandlesHostBits()
    {
        // "192.0.2.5/24" should be treated as "192.0.2.0/24" (host bits ignored in network)
        var trusted = new List<string> { "192.0.2.5/24" };
        
        Assert.True(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.0.2.100"), trusted));
        Assert.False(Lan.IsTrustedAddress(System.Net.IPAddress.Parse("192.0.3.100"), trusted));
    }
}