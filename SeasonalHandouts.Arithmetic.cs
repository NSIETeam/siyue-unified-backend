using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Siyue;

public sealed partial class SeasonalHandouts
{
    // Only complete, variable-free equalities are checked here. Equations with
    // symbols, rounding and proofs go to independent mathematical review.
    static readonly Regex NumericEquality = new(
        @"(?<![0-9a-zA-Z.√^*/+−-])(?<chain>[0-9(+\-][0-9.()+*/% \t-]*(?:=[ \t]*[0-9(+\-][0-9.()+*/% \t-]*)+)(?!(?:[ \t]*[a-zA-Z^√*/+=0-9.−-]|\s*[⋯…]))",
        RegexOptions.CultureInvariant);

    static bool HasFalseArithmetic(string solution)
    {
        var text=solution.Replace("²","^2").Replace("³","^3").Normalize(NormalizationForm.FormKC)
            .Replace('−','-').Replace('×','*').Replace('÷','/').Replace('·','*');
        foreach (Match match in NumericEquality.Matches(text)) {
            // A number after a separated operator may be the tail of a symbolic
            // expression (e.g. “3x + 5 = 17”), not a variable-free equality.
            var previous=match.Index-1;
            while (previous>=0 && char.IsWhiteSpace(text[previous])) previous--;
            if (previous>=0 && (char.IsAsciiLetterOrDigit(text[previous]) || ".√^*/+-(".Contains(text[previous]))) continue;
            var expressions=match.Groups["chain"].Value.Trim().TrimEnd('.').Split('=');
            if (expressions.Any(e=>e.Length>160)) continue;
            var values=new Fraction[expressions.Length];
            var understood=true;
            for (var i=0;i<values.Length;i++) {
                if (new NumericExpression(expressions[i]).TryRead(out values[i])) continue;
                understood=false; break;
            }
            if (understood && values.Skip(1).Any(other=>values[0].Top*other.Bottom!=other.Top*values[0].Bottom)) return true;
        }
        return false;
    }

    readonly record struct Fraction(BigInteger Top,BigInteger Bottom)
    {
        public Fraction Add(Fraction other,bool subtract) =>
            new(Top*other.Bottom+(subtract?-other.Top:other.Top)*Bottom,Bottom*other.Bottom);
        public Fraction Multiply(Fraction other,bool divide) => divide
            ? other.Top.IsZero ? throw new InvalidOperationException() : new(Top*other.Bottom,Bottom*other.Top)
            : new(Top*other.Top,Bottom*other.Bottom);
    }

    sealed class NumericExpression(string expression)
    {
        int at;
        public bool TryRead(out Fraction result)
        {
            try {
                result=Sum();
                return Take()=='\0';
            } catch(InvalidOperationException) {
                result=default; return false;
            }
        }
        char Take()
        {
            while (at<expression.Length && char.IsWhiteSpace(expression[at])) at++;
            return at<expression.Length ? expression[at] : '\0';
        }
        Fraction Sum()
        {
            var value=Product();
            while (Take() is '+' or '-') value=value.Add(ProductAfter(out var sign),sign=='-');
            return value;
        }
        Fraction ProductAfter(out char sign) { sign=expression[at++]; return Product(); }
        Fraction Product()
        {
            var value=Term();
            while (Take() is '*' or '/') {
                var op=expression[at++];
                value=value.Multiply(Term(),op=='/');
            }
            return value;
        }
        Fraction Term()
        {
            var negative=false;
            if (Take() is '+' or '-') negative=expression[at++]=='-';
            Fraction value;
            if (Take()=='(') {
                at++;
                value=Sum();
                if (Take()!=')') throw new InvalidOperationException();
                at++;
            } else {
                var start=at;
                while (at<expression.Length && (char.IsAsciiDigit(expression[at]) || expression[at]=='.')) at++;
                var number=expression[start..at];
                var dot=number.IndexOf('.');
                if (!BigInteger.TryParse(number.Replace(".",""),out var numerator) || dot>=0 && dot!=number.LastIndexOf('.'))
                    throw new InvalidOperationException();
                value=new(numerator,dot<0 ? BigInteger.One : BigInteger.Pow(10,number.Length-dot-1));
            }
            if (Take()=='%') { at++; value=new(value.Top,value.Bottom*100); }
            return negative ? new(-value.Top,value.Bottom) : value;
        }
    }
}
