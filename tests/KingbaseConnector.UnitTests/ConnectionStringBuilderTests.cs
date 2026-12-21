using System.Data.Common;

namespace KingbaseConnector.UnitTests;

public class ConnectionStringBuilderTests
{
    [Fact]
    public void MultipleHostsAcceptOneSharedPortOrAnAlignedPortList()
    {
        var shared = new KingbaseConnectionStringBuilder("Host=one,two;Port=5433;Database=d;Username=u");
        shared.Validate();
        Assert.Equal(new[] { ("one", 5433), ("two", 5433) }, shared.Endpoints());
        Assert.Equal(5433, shared.Port);

        var aligned = new KingbaseConnectionStringBuilder("Host=one, two;Port=5432, 5433;Database=d;Username=u");
        aligned.Validate();
        Assert.Equal(new[] { ("one", 5432), ("two", 5433) }, aligned.Endpoints());
        Assert.Equal(5432, aligned.Port);
        var copy = new KingbaseConnectionStringBuilder(aligned.ConnectionString);
        Assert.Equal(aligned.Endpoints(), copy.Endpoints());
        copy.Validate();
    }

    [Fact]
    public void InvalidHostAndPortListsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new KingbaseConnectionStringBuilder("Host=one,,two;Database=d;Username=u").Validate());
        Assert.Throws<ArgumentException>(() => new KingbaseConnectionStringBuilder("Host=one,two;Port=5432,5433,5434;Database=d;Username=u").Validate());
        Assert.Throws<ArgumentException>(() => new KingbaseConnectionStringBuilder("Host=one,two;Port=5432,70000;Database=d;Username=u"));
        Assert.Throws<ArgumentException>(() => new KingbaseConnectionStringBuilder("Host=one,two;Port=0,5433;Database=d;Username=u"));
        Assert.Throws<ArgumentException>(() => new KingbaseConnectionStringBuilder("Host=one, ;Database=d;Username=u").Validate());
    }

    [Fact]
    public void AutomaticPreparationSettingsNormalizeAliasesAndPoolIdentity()
    {
        var defaults = new KingbaseConnectionStringBuilder();
        Assert.Equal(0, defaults["Max Auto Prepare"]);
        Assert.Equal(5, defaults["Auto Prepare Min Usages"]);
        var settings = new KingbaseConnectionStringBuilder("Host=h;Database=d;Username=u;MaxAutoPrepare=2;AutoPrepareMinUsages=3");
        settings.Validate();
        Assert.Equal(2, settings["Max Auto Prepare"]);
        Assert.Equal(3, settings["Auto Prepare Min Usages"]);
        Assert.Contains("Max Auto Prepare=2", settings.ConnectionString);
        var different = new KingbaseConnectionStringBuilder(settings.ConnectionString);
        different["Auto Prepare Min Usages"] = 4;
        Assert.NotEqual(settings.GetPoolKey(), different.GetPoolKey());
        different.AutoPrepareMinUsages = 3;
        different.MaxAutoPrepare = 0;
        Assert.NotEqual(settings.GetPoolKey(), different.GetPoolKey());
        different.MaxAutoPrepare = 64; different.AutoPrepareMinUsages = int.MaxValue; different.Validate();
        Assert.Equal(64, different.MaxAutoPrepare); Assert.Equal(int.MaxValue, different.AutoPrepareMinUsages);
    }

    [Fact]
    public void KeepAliveDefaultsToZeroAndRejectsNegativeValues()
    {
        Assert.Equal(0, new KingbaseConnectionStringBuilder()["Keep Alive"]);
        var settings = new KingbaseConnectionStringBuilder("Host=h;Database=d;Username=u;KeepAlive=30");
        Assert.Equal(30, settings.KeepAlive);
        Assert.Contains("Keep Alive=30", settings.ConnectionString);
        Assert.NotEqual(new KingbaseConnectionStringBuilder("Host=h;Database=d;Username=u").GetPoolKey(), settings.GetPoolKey());
        settings.Validate();
        Assert.Throws<ArgumentException>(() => new KingbaseConnectionStringBuilder("Host=h;Database=d;Username=u;Keep Alive=-1"));
    }

    [Fact]
    public void EnlistDefaultsToTrueAndAcceptsBooleanValues()
    {
        var defaults = new KingbaseConnectionStringBuilder();
        Assert.True(defaults.Enlist);
        Assert.False(defaults.ContainsKey("Enlist"));
        var optedOut = new KingbaseConnectionStringBuilder("Host=h;Database=d;Username=u;Enlist=false");
        Assert.False(optedOut.Enlist);
        Assert.True(optedOut["Enlist"] is false);
        Assert.NotEqual(defaults.GetPoolKey(), optedOut.GetPoolKey());
        Assert.Throws<ArgumentException>(() => new KingbaseConnectionStringBuilder("Host=h;Database=d;Username=u;Enlist=maybe"));
        optedOut.Validate();
    }

    [Fact]
    public void DefaultsAreExplicitAndDoNotPopulateTheConnectionString()
    {
        var builder = new KingbaseConnectionStringBuilder();
        Assert.Equal("", builder.ConnectionString);
        Assert.Equal(54321, builder.Port);
        Assert.Equal(KingbaseCompatibilityMode.Auto, builder.CompatibilityMode);
        Assert.Equal(KingbaseSslMode.VerifyFull, builder.SslMode);
        Assert.True(builder.Pooling);
        Assert.Equal(0, builder.MinPoolSize);
        Assert.Equal(100, builder.MaxPoolSize);
        Assert.Equal(15, builder.Timeout);
        Assert.Equal(30, builder.CommandTimeout);
        Assert.Equal(5, builder.CleanupTimeout);
        Assert.Equal(300, builder.ConnectionIdleLifetime);
        Assert.Equal(10, builder.ConnectionPruningInterval);
        Assert.Equal(0, builder.ConnectionLifetime);
        Assert.Equal("UTF8", builder.ClientEncoding);
        Assert.False(builder.ContainsKey("Port"));
        Assert.False(builder.ShouldSerialize("Port"));
    }

    [Fact]
    public void QuotedUnicodeAndPasswordRoundTripThroughCanonicalKeywords()
    {
        var builder = new KingbaseConnectionStringBuilder(
            "Server=localhost;Initial Catalog=数据库;User ID=app;Pwd=\"a;\"\"b=密码\";ApplicationName='my;app'");
        Assert.Equal("a;\"b=密码", builder.Password);
        Assert.Equal("数据库", builder.Database);
        Assert.Equal("my;app", builder.ApplicationName);
        Assert.True(builder.ContainsKey("Host"));
        Assert.True(builder.ContainsKey("Server"));
        Assert.DoesNotContain("Pwd=", builder.ConnectionString);
        var copy = new KingbaseConnectionStringBuilder(builder.ConnectionString);
        Assert.Equal(builder.ConnectionString, copy.ConnectionString);
        copy.Validate();
    }

    [Fact]
    public void DuplicateCanonicalAndAliasKeysUseLastAssignmentIncludingThroughTheBaseClass()
    {
        DbConnectionStringBuilder builder = new KingbaseConnectionStringBuilder();
        builder.ConnectionString = "Host=first;Server=second;Host=third;Database=db;Username=user";
        Assert.Equal("third", builder["Data Source"]);
        Assert.Equal(3, builder.Count);
        builder["SERVER"] = "fourth";
        Assert.Equal("fourth", builder["Host"]);
        Assert.True(builder.Remove("data source"));
        Assert.False(builder.ContainsKey("Server"));
        Assert.Equal("", builder["Host"]);
        builder.Clear();
        Assert.Empty(builder.ConnectionString);
    }

    [Theory]
    [InlineData("CompatibilityMode=MySql", true)]
    [InlineData("CompatibilityMode=Oracle", true)]
    public void CompatibilityModesAreAccepted(string options, bool valid)
    {
        var builder = new KingbaseConnectionStringBuilder("Host=host;Database=db;Username=app;" + options);
        if (valid) builder.Validate();
        else Assert.Throws<ArgumentException>(builder.Validate);
    }

    [Theory]
    [InlineData("Database=db;Username=app")]
    [InlineData("Host=host;Username=app")]
    [InlineData("Host=host;Database=db")]
    [InlineData("Host=' ';Database=db;Username=app")]
    [InlineData("Host=host;Database=' ';Username=app")]
    [InlineData("Host=host;Database=db;Username=' '")]
    [InlineData("Host=host;Database=db;Username=app;Minimum Pool Size=101")]
    public void ValidationRejectsMissingIdentityAndConflictingPoolBounds(string connectionString)
    {
        var builder = new KingbaseConnectionStringBuilder(connectionString);
        Assert.Throws<ArgumentException>(builder.Validate);
    }

    [Theory]
    [InlineData("Port", "0")]
    [InlineData("Port", "65536")]
    [InlineData("Timeout", "-1")]
    [InlineData("Command Timeout", "-1")]
    [InlineData("Max Auto Prepare", "-1")]
    [InlineData("Max Auto Prepare", "65")]
    [InlineData("Auto Prepare Min Usages", "0")]
    [InlineData("Auto Prepare Min Usages", "-1")]
    [InlineData("Auto Prepare Min Usages", "2147483648")]
    [InlineData("Cleanup Timeout", "0")]
    [InlineData("Minimum Pool Size", "-1")]
    [InlineData("Maximum Pool Size", "0")]
    [InlineData("Connection Idle Lifetime", "-1")]
    [InlineData("Connection Pruning Interval", "0")]
    [InlineData("Connection Lifetime", "-1")]
    [InlineData("Pooling", "maybe-secret")]
    [InlineData("Wire Protocol", "MySql")]
    [InlineData("WireProtocol", "Auto")]
    [InlineData("WireProtocol", "1")]
    [InlineData("CompatibilityMode", "5")]
    [InlineData("CompatibilityMode", "ExpectedMode")]
    [InlineData("Ssl Mode", "Prefer")]
    [InlineData("Client Encoding", "LATIN1")]
    [InlineData("Timeout", "2147483648")]
    [InlineData("Timeout", "1.5")]
    [InlineData("Timeout", "not-a-number-secret")]
    [InlineData("ExpectedMode", "Oracle")]
    [InlineData("secret-key", "secret-value")]
    public void InvalidValuesNeverEchoInputOrExposeAnInnerException(string keyword, string value)
    {
        DbConnectionStringBuilder builder = new KingbaseConnectionStringBuilder();
        var exception = Assert.Throws<ArgumentException>(() => builder[keyword] = value);
        Assert.DoesNotContain("secret", exception.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Null(exception.InnerException);
        Assert.Empty(builder.ConnectionString);
    }

    [Fact]
    public void ObjectAssignmentsDoNotTruncateNumbersOrAcceptUndefinedEnumValues()
    {
        var builder = new KingbaseConnectionStringBuilder();
        Assert.Throws<ArgumentException>(() => builder["Port"] = 42.5);
        Assert.Throws<ArgumentException>(() => builder["Port"] = true);
        Assert.Throws<ArgumentException>(() => builder["CompatibilityMode"] = (KingbaseCompatibilityMode)42);
        Assert.Throws<ArgumentException>(() => builder["Pooling"] = 1);
        builder["Port"] = 65535L;
        Assert.Equal(65535, builder.Port);
        builder.Timeout = 0;
        builder.CommandTimeout = 0;
        Assert.Equal(0, builder.Timeout);
    }

    [Fact]
    public void NullRemovesExplicitValuesAndRestoresDefaults()
    {
        DbConnectionStringBuilder builder = new KingbaseConnectionStringBuilder("Port=3307;Password=secret");
        builder["Port"] = null!;
        Assert.False(builder.ContainsKey("Port"));
        Assert.Equal(54321, builder["Port"]);
        Assert.True(builder.Remove("Pwd"));
        Assert.False(builder.Remove("Pwd"));
        Assert.False(builder.TryGetValue("unknown", out _));
        Assert.False(builder.ContainsKey("unknown"));
        Assert.False(builder.Remove("unknown"));
        Assert.False(builder.ShouldSerialize("unknown"));
    }

    [Fact]
    public void PasswordIsOnlyIncludedWhenExplicitlyRequestingTheConnectionString()
    {
        var builder = new KingbaseConnectionStringBuilder("Host=host;Password=\"super;secret\";Username=app");
        Assert.Contains("super;secret", builder.ConnectionString);
        Assert.DoesNotContain("super", builder.ToString());
        Assert.DoesNotContain("secret", builder.GetRedactedConnectionString());
        Assert.DoesNotContain("Password", builder.GetRedactedConnectionString());
        Assert.Equal("super;secret", builder.Password);
    }

    [Fact]
    public void RejectedMutationsRetainThePreviousValidValue()
    {
        var builder = new KingbaseConnectionStringBuilder("Port=1234;Password=secret");
        Assert.Throws<ArgumentException>(() => builder["Port"] = "bad-secret");
        Assert.Equal(1234, builder.Port);
        Assert.Equal("secret", builder.Password);
    }

    [Theory]
    [InlineData("Host")]
    [InlineData("Database")]
    [InlineData("Username")]
    [InlineData("Password")]
    [InlineData("Application Name")]
    [InlineData("Search Path")]
    [InlineData("Timezone")]
    [InlineData("Root Certificate")]
    public void ZeroBytesAreRejectedBeforeProtocolEncoding(string keyword)
    {
        var builder = new KingbaseConnectionStringBuilder();
        Assert.Throws<ArgumentException>(() => builder[keyword] = "value\0secret");
    }

    [Fact]
    public void ValuesUseInvariantCultureAndCaseInsensitiveEnumNames()
    {
        var builder = new KingbaseConnectionStringBuilder(
            "host=h;database=d;username=u;compatibility mode=oracle;sslmode=verifyfull;pooling=FALSE");
        builder.Validate();
        Assert.Equal(KingbaseCompatibilityMode.Oracle, builder.CompatibilityMode);
        Assert.Equal(KingbaseSslMode.VerifyFull, builder.SslMode);
        Assert.False(builder.Pooling);
    }
}
