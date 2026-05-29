using System.DirectoryServices.Protocols;
using NewLapsGui.Core;
using NewLapsGui.Infrastructure.Directory;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class LdapErrorMapperTests
{
    [Fact]
    public void MapResultCode_InsufficientAccessRights_OnRead_IsReadAccessDenied()
    {
        Assert.Equal(
            LapsErrorCode.ReadAccessDenied,
            LdapErrorMapper.MapResultCode(ResultCode.InsufficientAccessRights, LdapOperation.Read));
    }

    [Fact]
    public void MapResultCode_InsufficientAccessRights_OnModify_IsRotateAccessDenied()
    {
        Assert.Equal(
            LapsErrorCode.RotateAccessDenied,
            LdapErrorMapper.MapResultCode(ResultCode.InsufficientAccessRights, LdapOperation.Modify));
    }

    [Fact]
    public void MapResultCode_NoSuchObject_IsComputerNotFound()
    {
        Assert.Equal(
            LapsErrorCode.ComputerNotFound,
            LdapErrorMapper.MapResultCode(ResultCode.NoSuchObject, LdapOperation.Read));
    }

    [Theory]
    [InlineData(ResultCode.Busy)]
    [InlineData(ResultCode.Unavailable)]
    [InlineData(ResultCode.TimeLimitExceeded)]
    public void MapResultCode_ServerUnavailableCodes_IsDomainControllerUnreachable(ResultCode code)
    {
        Assert.Equal(
            LapsErrorCode.DomainControllerUnreachable,
            LdapErrorMapper.MapResultCode(code, LdapOperation.Read));
    }

    [Theory]
    [InlineData(ResultCode.ConstraintViolation)]
    [InlineData(ResultCode.Other)]
    public void MapResultCode_UnrecognizedCode_IsUnknown(ResultCode code)
    {
        Assert.Equal(LapsErrorCode.Unknown, LdapErrorMapper.MapResultCode(code, LdapOperation.Read));
    }

    [Theory]
    [InlineData(81)] // ServerDown
    [InlineData(85)] // Timeout
    [InlineData(91)] // ConnectError
    public void MapConnectionError_TransportCodes_IsDomainControllerUnreachable(int errorCode)
    {
        Assert.Equal(LapsErrorCode.DomainControllerUnreachable, LdapErrorMapper.MapConnectionError(errorCode));
    }

    [Fact]
    public void MapConnectionError_UnknownCode_IsUnknown()
    {
        Assert.Equal(LapsErrorCode.Unknown, LdapErrorMapper.MapConnectionError(1));
    }
}
