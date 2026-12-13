using Avklare.Recon.Application;
using Avklare.Recon.Core;

namespace Avklare.Recon.Sources.Xrpl;

public static class XrplPortfolioDeclarations
{
    public static void ValidateAddress(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        XrplTestnetSession.ValidateScope(address,"XRP",null,2,2);
    }
    public static OpeningDeclaration Canonicalize(OpeningDeclaration declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        if(string.IsNullOrEmpty(declaration.Currency)||string.IsNullOrEmpty(declaration.Quantity)) throw new ArgumentException("Currency and exact quantity are required for a declared asset.");
        var currency=declaration.Currency;
        if(declaration.Quantity.Length>300 || !(currency=="XRP" && declaration.Issuer is null ||
            declaration.Issuer is not null && (currency.Length==3 && currency!="XRP" && currency.All(c=>char.IsAsciiLetterUpper(c)||char.IsAsciiDigit(c)) ||
                currency.Length==40 && currency[..2]!="00" && currency.All(c=>char.IsAsciiDigit(c)||c is >= 'A' and <= 'F'))))
            throw new ArgumentException("Use XRP drops or an exact uppercase currency identity and classic issuer. Unsupported aliases are rejected.");
        if(declaration.Issuer is not null) ValidateAddress(declaration.Issuer);
        var quantity=ExactQuantity.Parse(declaration.Quantity);
        if(declaration.Issuer is null && quantity.ToScaledInteger(0).Sign<0) throw new ArgumentException("XRP drops must be nonnegative integers.");
        var canonical=quantity.ToString();
        if(canonical.TrimStart('-').Split('.')[0].Length>128) throw new ArgumentException("Quantity exceeds retained declaration bounds.");
        return declaration with {Quantity=canonical};
    }
    public static WalletCommand Validate(WalletCommand command)
    {
        ValidateAddress(command.Address);
        if(command.OperationId==Guid.Empty || command.WalletId==Guid.Empty || command.Label is null || command.Label.Length is <1 or >100 ||
            string.IsNullOrWhiteSpace(command.Label) || command.OpeningDate.TimeOfDay!=TimeSpan.Zero || command.OpeningDate.Kind==DateTimeKind.Local ||
            command.Balances.Count>16 || command.Action is not ("Register" or "Revise" or "Retire" or "Reactivate")) throw new ArgumentException("Invalid wallet declaration.");
        var balances=command.Balances.Select(Canonicalize).OrderBy(b=>b.Currency,StringComparer.Ordinal).ThenBy(b=>b.Issuer,StringComparer.Ordinal).ToArray();
        if(balances.Select(b=>(b.Currency,b.Issuer)).Distinct().Count()!=balances.Length) throw new ArgumentException("Duplicate asset identity.");
        return command with{Balances=balances};
    }
}
