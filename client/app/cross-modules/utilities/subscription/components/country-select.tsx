import { getLanguageCode } from "@seliseblocks/genesis-os";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui-kits/select/select";

/** ISO 3166-1 alpha-2, every assigned code. The server validates against the same list. */
// eslint-disable-next-line no-restricted-syntax -- ISO codes, not prose
const ISO_COUNTRY_CODES = "AD AE AF AG AI AL AM AO AQ AR AS AT AU AW AX AZ BA BB BD BE BF BG BH BI BJ BL BM BN BO BQ BR BS BT BV BW BY BZ CA CC CD CF CG CH CI CK CL CM CN CO CR CU CV CW CX CY CZ DE DJ DK DM DO DZ EC EE EG EH ER ES ET FI FJ FK FM FO FR GA GB GD GE GF GG GH GI GL GM GN GP GQ GR GS GT GU GW GY HK HM HN HR HT HU ID IE IL IM IN IO IQ IR IS IT JE JM JO JP KE KG KH KI KM KN KP KR KW KY KZ LA LB LC LI LK LR LS LT LU LV LY MA MC MD ME MF MG MH MK ML MM MN MO MP MQ MR MS MT MU MV MW MX MY MZ NA NC NE NF NG NI NL NO NP NR NU NZ OM PA PE PF PG PH PK PL PM PN PR PS PT PW PY QA RE RO RS RU RW SA SB SC SD SE SG SH SI SJ SK SL SM SN SO SR SS ST SV SX SY SZ TC TD TF TG TH TJ TK TL TM TN TO TR TT TV TW TZ UA UG UM US UY UZ VA VC VE VG VI VN VU WF WS YE YT ZA ZM ZW".split(" ");

/** The country's name in the UI language; the code itself when the runtime has no name for it. */
export const countryName = (code: string): string => {
  try {
    return new Intl.DisplayNames([getLanguageCode()], { type: "region" }).of(code) ?? code;
  } catch {
    return code;
  }
};

interface CountrySelectProps {
  id: string;
  value: string;
  onChange: (code: string) => void;
  placeholder?: string;
}

/**
 * A country picked by name, stored as its ISO code. Typed codes are how a Bangladeshi address came
 * to be saved as BA, which is Bosnia and Herzegovina: a name cannot be mistaken that way. A stored
 * code outside the list is kept as an option, so an old value shows rather than vanishing.
 */
export function CountrySelect({ id, value, onChange, placeholder }: Readonly<CountrySelectProps>) {
  const code = value.trim().toUpperCase();
  const codes =
    code && !ISO_COUNTRY_CODES.includes(code) ? [code, ...ISO_COUNTRY_CODES] : ISO_COUNTRY_CODES;
  const options = codes
    .map((option) => ({ code: option, name: countryName(option) }))
    .sort((left, right) => left.name.localeCompare(right.name));

  return (
    <Select value={code || undefined} onValueChange={onChange}>
      <SelectTrigger id={id} className="w-full" data-testid={`${id}-select`}>
        <SelectValue placeholder={placeholder} />
      </SelectTrigger>
      <SelectContent>
        {options.map((option) => (
          <SelectItem key={option.code} value={option.code}>
            {option.name} ({option.code})
          </SelectItem>
        ))}
      </SelectContent>
    </Select>
  );
}
