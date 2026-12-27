namespace FinTrak.Core.Exceptions;

public class BadRequestException(string message, string? code = null) : AppException(400, message, code);
public class UnauthorizedException(string message, string? code = null) : AppException(401, message, code);
/// <summary> The requested thing is not available to the requesting identity. Always a 403.</summary>
public class ActionForbiddenExceiption(string message, string? code = null) : AppException(403, message, code);
/// <summary>The requested thing doesn't exist (or isn't visible to this user). Always a 404.</summary>
public class NotFoundException(string message, string? code = null) : AppException(404, message, code);
/// <summary>The request conflicts with the current state of the target resource (The request is valid, but cannot be applied as-is).</summary>
public class ConflictException(string message, string? code = null) : AppException(409, message, code);
/// <summary>The requested Plaid item cancellation did not go through; Plaid returned an error during revocation.</summary>
public class PlaidRevocationException(string message, string? code = null) : AppException(502, message, code);
/// <summary>Going.Plaid API not responding correctly for either client or user error.</summary>
public class PlaidApiException(string message, string? code = null) : AppException(502, message, code);



