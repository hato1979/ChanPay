using ChanPay.Web.Models;

namespace ChanPay.Web.Services;

public sealed class SalaryTransferDraft
{
    private string number = "";
    private string amount = "";

    public string Number
    {
        get => number;
        set
        {
            value = value.Trim();
            if (number == value) return;
            number = value;
            ClearTarget();
        }
    }

    public string Amount
    {
        get => amount;
        set
        {
            if (amount == value) return;
            amount = value;
            Confirmed = false;
        }
    }

    public TargetResponse? Target { get; private set; }
    public bool Confirmed { get; private set; }

    public void SetTarget(TargetResponse target)
    {
        if (!string.Equals(target.Number, Number, StringComparison.Ordinal))
        {
            ClearTarget();
            return;
        }

        Target = target;
        Confirmed = false;
    }

    public bool TryConfirm()
    {
        Confirmed = Target is not null && Target.Number == Number && InputValidation.IsPositiveAmount(Amount);
        return Confirmed;
    }

    public bool CanSubmit => Confirmed && Target is not null && Target.Number == Number && InputValidation.IsPositiveAmount(Amount);
    public void ResetConfirmation() => Confirmed = false;
    public void ClearTarget() { Target = null; Confirmed = false; }
}
