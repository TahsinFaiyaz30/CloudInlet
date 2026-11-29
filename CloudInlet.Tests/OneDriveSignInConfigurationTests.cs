using CloudInlet.Core.OneDrive;
using CloudInlet.Application;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class OneDriveSignInConfigurationTests
{
    [TestMethod]
    public void WhitespaceOverridesUseTheNormalPublicClientAuthority()
    {
        var configured = OneDriveSignInConfiguration.Resolve(" \t ", "\r\n ");
        var normal = OneDriveSignInConfiguration.Resolve();
        Assert.AreEqual(normal, configured);
        Assert.AreEqual("a240d3d5-3a5c-4af8-a2a1-adb8299d5371", configured.ClientId);
        Assert.AreEqual("common", configured.Tenant);
        var request = new OneDriveAuthClient(configured.ClientId, configured.Tenant)
            .CreateAuthorizationRequest(new("http://localhost:5000/callback/"));
        StringAssert.Contains(request.AuthorizationUri.AbsolutePath, "/common/oauth2/v2.0/authorize");
    }

    [TestMethod]
    public void CustomApplicationWithoutTenantKeepsPersonalAndWorkAccountSignIn()
    {
        var configured = OneDriveSignInConfiguration.Resolve(" {AABCAD61-318B-400D-9804-E8C129173570} ");
        Assert.AreEqual("aabcad61-318b-400d-9804-e8c129173570", configured.ClientId);
        Assert.AreEqual("common", configured.Tenant);
    }

    [TestMethod]
    public void TenantOverrideCanUseTheBuiltInApplication()
    {
        var configured = OneDriveSignInConfiguration.Resolve(tenantOverride: " example.onmicrosoft.com ");
        Assert.AreEqual(OneDriveSignInConfiguration.Resolve().ClientId, configured.ClientId);
        Assert.AreEqual("example.onmicrosoft.com", configured.Tenant);
        var request = new OneDriveAuthClient(configured.ClientId, configured.Tenant)
            .CreateAuthorizationRequest(new("http://localhost:5000/callback/"));
        StringAssert.Contains(request.AuthorizationUri.AbsolutePath, "/example.onmicrosoft.com/oauth2/v2.0/authorize");
    }

    [DataTestMethod]
    [DataRow("not-an-application-id")]
    [DataRow("00000000-0000-0000-0000-000000000000")]
    [DataRow(OneDriveSignInConfiguration.PreviousClientId)]
    public void InvalidApplicationOverrideCannotSilentlyFallBack(string clientId)
    {
        Assert.ThrowsException<ArgumentException>(() => OneDriveSignInConfiguration.Resolve(clientId));
    }

    [DataTestMethod]
    [DataRow("https://login.microsoftonline.com/common")]
    [DataRow("common/../organizations")]
    [DataRow("tenant name")]
    [DataRow("common?prompt=none")]
    public void InvalidAuthorityOverrideCannotSilentlyFallBack(string tenant)
    {
        Assert.ThrowsException<ArgumentException>(() => OneDriveSignInConfiguration.Resolve(tenantOverride: tenant));
    }

    [TestMethod]
    public void ReconnectingTheSameDriveWithCloudInletPreservesExistingTransferReferences()
    {
        const string drive = "test-drive", current = OneDriveSignInConfiguration.DefaultClientId, old = OneDriveSignInConfiguration.PreviousClientId;
        var previous = ClientController.OneDriveAccountId(old, drive, []);
        var fresh = ClientController.OneDriveAccountId(current, drive, []);
        var account = new ClientStorage.OneDriveConnection(previous, "Example", old, "common", new("fixture", "fixture", DateTimeOffset.UnixEpoch, ""));
        Assert.AreNotEqual(previous, fresh);
        Assert.AreEqual(previous, ClientController.OneDriveAccountId(current, drive, [account]));
        Assert.AreEqual(previous, ClientController.OneDriveAccountId(current, drive, [account with { ClientId = current }]));
        Assert.AreNotEqual(previous, ClientController.OneDriveAccountId(current, "another-drive", [account]));
        var custom = "adbbcba2-f8a8-46f6-8c02-19bdf9f931dd";
        Assert.AreEqual(fresh, ClientController.OneDriveAccountId(current, drive, [account with { ClientId = custom }]));
        Assert.AreEqual(fresh, ClientController.OneDriveAccountId(current, drive, [account, account with { Id = fresh, ClientId = current }]));
    }
}
