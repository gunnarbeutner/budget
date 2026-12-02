using System.Text.Json;
using OpenBudget.Models;

namespace OpenBudget.Payments;

/// <summary>The API's names of states and other values.</summary>
public static class PaymentText
{
    public static string Of<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    /// <summary>The API's <c>approve</c>.</summary>
    public static string Approve(Payment payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return payment.State switch
        {
            PaymentState.SigningIn when payment.SignInApproval => "signIn",
            PaymentState.Submitting or PaymentState.AwaitingApproval or PaymentState.NeedsUser => Of(payment.Approval),
            _ => Of(PaymentApproval.Wait),
        };
    }
}
