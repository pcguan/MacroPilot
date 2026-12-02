using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace MacroPilot.Cloud;

public static class CloudSignIn
{
    public static async Task<bool> Restore(CloudClient client, CloudAccountStore account, CancellationToken ct)
    {
        if (!account.State.AutoLogin) return false;
        if (client.Session != null)
        {
            try { await client.CheckSession(ct); return true; }
            catch (CloudApiException ex) when (ex.Status == HttpStatusCode.Unauthorized) { }
        }
        // Network failure is not a credential failure: never fall back or retry in a loop.
        if (!account.CanLoginWithPassword) return false;
        try
        {
            await client.Login(account.State.Username, account.State.Password, false, ct);
            return true;
        }
        catch (CloudApiException ex) when (ex.Status == HttpStatusCode.Unauthorized)
        { account.StopAutoLogin(); throw; }
    }
}
