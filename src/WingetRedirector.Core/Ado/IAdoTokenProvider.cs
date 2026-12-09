namespace WingetRedirector.Core.Ado;

public interface IParentWindowProvider
{
    nint GetParentWindowHandle();
}

public interface IAdoTokenProvider
{
    Task<string> GetAccessTokenAsync(string tenantId, CancellationToken cancellationToken = default);

    Task<string> InteractiveSignInAsync(string tenantId, CancellationToken cancellationToken = default);

    void Invalidate(string tenantId);
}
