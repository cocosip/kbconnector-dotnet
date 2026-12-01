using System.Data.Common;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.UnitTests;

/// <summary>E94: the server-error contract that a retry strategy (for example an EF execution strategy) reads.</summary>
public sealed class ErrorContractTests
{
    [Theory]
    [InlineData("08000")]
    [InlineData("08001")]
    [InlineData("08003")]
    [InlineData("08006")]
    [InlineData("08P01")]
    [InlineData("40001")]
    [InlineData("40P01")]
    [InlineData("53000")]
    [InlineData("53100")]
    [InlineData("53200")]
    [InlineData("53300")]
    [InlineData("57P01")]
    [InlineData("57P02")]
    [InlineData("57P03")]
    [InlineData("57P04")]
    [InlineData("58030")]
    public void ConnectionResourceAndShutdownClassesAreTransient(string state) =>
        Assert.True(Error(state).IsTransient, state);

    [Theory]
    [InlineData("28P01")]
    [InlineData("22012")]
    [InlineData("23505")]
    [InlineData("42601")]
    [InlineData("42P01")]
    [InlineData("57014")]
    [InlineData("25000")]
    [InlineData("XX000")]
    public void UserCancellationAndInternalErrorsAreNotTransient(string state) =>
        Assert.False(Error(state).IsTransient, state);

    [Fact]
    public void TransienceIsVisibleThroughTheBaseContract()
    {
        DbException error = Error("40001");
        Assert.True(error.IsTransient);
        Assert.Equal("40001", error is KingbaseException kingbase ? kingbase.SqlState : null);
        DbException permanent = Error("23505");
        Assert.False(permanent.IsTransient);
    }

    [Fact]
    public void ExceptionMessageCarriesOnlyTheStateAndNeverTheRawServerText()
    {
        var error = Error("23505");
        Assert.DoesNotContain("private detail", error.Message, StringComparison.Ordinal);
        Assert.Contains("23505", error.Message, StringComparison.Ordinal);
        Assert.Equal("private detail", error.MessageText);
        Assert.Equal("private hint", error.Hint);
    }

    static KingbaseException Error(string state) => new(new PgServerError(new Dictionary<byte, string>
    {
        [(byte)'S'] = "ERROR",
        [(byte)'C'] = state,
        [(byte)'M'] = "private detail",
        [(byte)'H'] = "private hint"
    }));
}
