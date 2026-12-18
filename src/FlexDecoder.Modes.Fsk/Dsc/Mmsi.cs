using System.Collections.Frozen;

namespace FlexDecoder.Modes.Fsk.Dsc;

/// <summary>
/// Maritime Mobile Service Identities: the station kind and the country from its MID (Maritime
/// Identification Digits). The MID table was written from memory of the ITU list (it could not be
/// fetched while writing it): check doubtful entries against ITU-R MARS before relying on them.
/// </summary>
public static class Mmsi
{
    /// <summary>The 9-digit MMSI from the 10 digits of five DSC symbols (the last digit is always 0).</summary>
    public static string? FromDigits(string? digits) => digits is { Length: 10 } ? digits[..9] : digits;

    /// <summary>Kind ("coast", "group", "SAR aircraft", … or null for a ship) and country.</summary>
    public static (string? Kind, string? Country) Describe(string mmsi)
    {
        if (mmsi.Length != 9 || !mmsi.All(char.IsAsciiDigit))
        {
            return (null, null);
        }

        return mmsi switch
        {
            _ when mmsi.StartsWith("00", StringComparison.Ordinal) => ("coast", Country(mmsi[2..5])),
            _ when mmsi.StartsWith('0') => ("group", Country(mmsi[1..4])),
            _ when mmsi.StartsWith("111", StringComparison.Ordinal) => ("SAR aircraft", Country(mmsi[3..6])),
            _ when mmsi.StartsWith("970", StringComparison.Ordinal) => ("AIS-SART", null),
            _ when mmsi.StartsWith("972", StringComparison.Ordinal) => ("MOB device", null),
            _ when mmsi.StartsWith("974", StringComparison.Ordinal) => ("EPIRB-AIS", null),
            _ when mmsi.StartsWith("98", StringComparison.Ordinal) => ("craft with parent ship", Country(mmsi[2..5])),
            _ when mmsi.StartsWith("99", StringComparison.Ordinal) => ("aid to navigation", Country(mmsi[2..5])),
            _ when mmsi.StartsWith('8') => ("handheld", Country(mmsi[1..4])),
            _ => (null, Country(mmsi[..3])),
        };
    }

    public static string? Country(string mid) =>
        int.TryParse(mid, out var m) && Mids.TryGetValue(m, out var c) ? c : null;

    private static readonly FrozenDictionary<int, string> Mids = Build();

    private static FrozenDictionary<int, string> Build()
    {
        var d = new Dictionary<int, string>();
        void Add(string country, params int[] mids)
        {
            foreach (var m in mids)
            {
                d[m] = country;
            }
        }

        // Europe
        Add("Albania", 201); Add("Andorra", 202); Add("Austria", 203); Add("Azores", 204); Add("Belgium", 205);
        Add("Belarus", 206); Add("Bulgaria", 207); Add("Vatican", 208); Add("Cyprus", 209, 210, 212);
        Add("Germany", 211, 218); Add("Georgia", 213); Add("Moldova", 214); Add("Malta", 215, 229, 248, 249, 256);
        Add("Armenia", 216); Add("Denmark", 219, 220); Add("Spain", 224, 225); Add("France", 226, 227, 228);
        Add("Finland", 230); Add("Faroe Islands", 231); Add("United Kingdom", 232, 233, 234, 235);
        Add("Gibraltar", 236); Add("Greece", 237, 239, 240, 241); Add("Croatia", 238); Add("Morocco", 242);
        Add("Hungary", 243); Add("Netherlands", 244, 245, 246); Add("Italy", 247); Add("Ireland", 250);
        Add("Iceland", 251); Add("Liechtenstein", 252); Add("Luxembourg", 253); Add("Monaco", 254);
        Add("Madeira", 255); Add("Norway", 257, 258, 259); Add("Poland", 261); Add("Montenegro", 262);
        Add("Portugal", 263); Add("Romania", 264); Add("Sweden", 265, 266); Add("Slovakia", 267);
        Add("San Marino", 268); Add("Switzerland", 269); Add("Czech Republic", 270); Add("Türkiye", 271);
        Add("Ukraine", 272); Add("Russia", 273); Add("North Macedonia", 274); Add("Latvia", 275);
        Add("Estonia", 276); Add("Lithuania", 277); Add("Slovenia", 278); Add("Serbia", 279);

        // North and Central America, Caribbean
        Add("Anguilla", 301); Add("Alaska (USA)", 303); Add("Antigua and Barbuda", 304, 305);
        Add("Curaçao / Sint Maarten / Bonaire", 306); Add("Aruba", 307); Add("Bahamas", 308, 309, 311);
        Add("Bermuda", 310); Add("Belize", 312); Add("Barbados", 314); Add("Canada", 316);
        Add("Cayman Islands", 319); Add("Costa Rica", 321); Add("Cuba", 323); Add("Dominica", 325);
        Add("Dominican Republic", 327); Add("Guadeloupe", 329); Add("Grenada", 330); Add("Greenland", 331);
        Add("Guatemala", 332); Add("Honduras", 334); Add("Haiti", 336); Add("USA", 338, 366, 367, 368, 369);
        Add("Jamaica", 339); Add("Saint Kitts and Nevis", 341); Add("Saint Lucia", 343); Add("Mexico", 345);
        Add("Martinique", 347); Add("Montserrat", 348); Add("Nicaragua", 350);
        Add("Panama", 351, 352, 353, 354, 355, 356, 357, 370, 371, 372, 373, 374);
        Add("Puerto Rico", 358); Add("El Salvador", 359); Add("Saint Pierre and Miquelon", 361);
        Add("Trinidad and Tobago", 362); Add("Turks and Caicos", 364);
        Add("Saint Vincent and the Grenadines", 375, 376, 377); Add("British Virgin Islands", 378);
        Add("US Virgin Islands", 379);

        // Asia
        Add("Afghanistan", 401); Add("Saudi Arabia", 403); Add("Bangladesh", 405); Add("Bahrain", 408);
        Add("Bhutan", 410); Add("China", 412, 413, 414); Add("Taiwan", 416); Add("Sri Lanka", 417);
        Add("India", 419); Add("Iran", 422); Add("Azerbaijan", 423); Add("Iraq", 425); Add("Israel", 428);
        Add("Japan", 431, 432); Add("Turkmenistan", 434); Add("Kazakhstan", 436); Add("Uzbekistan", 437);
        Add("Jordan", 438); Add("South Korea", 440, 441); Add("Palestine", 443); Add("North Korea", 445);
        Add("Kuwait", 447); Add("Lebanon", 450); Add("Kyrgyzstan", 451); Add("Macao", 453);
        Add("Maldives", 455); Add("Mongolia", 457); Add("Nepal", 459); Add("Oman", 461); Add("Pakistan", 463);
        Add("Qatar", 466); Add("Syria", 468); Add("United Arab Emirates", 470, 471); Add("Tajikistan", 472);
        Add("Yemen", 473, 475); Add("Hong Kong", 477); Add("Bosnia and Herzegovina", 478);

        // Oceania and South-East Asia
        Add("Adélie Land", 501); Add("Australia", 503); Add("Myanmar", 506); Add("Brunei", 508);
        Add("Micronesia", 510); Add("Palau", 511); Add("New Zealand", 512); Add("Cambodia", 514, 515);
        Add("Christmas Island", 516); Add("Cook Islands", 518); Add("Fiji", 520); Add("Cocos (Keeling) Islands", 523);
        Add("Indonesia", 525); Add("Kiribati", 529); Add("Laos", 531); Add("Malaysia", 533);
        Add("Northern Mariana Islands", 536); Add("Marshall Islands", 538); Add("New Caledonia", 540);
        Add("Niue", 542); Add("Nauru", 544); Add("French Polynesia", 546); Add("Philippines", 548);
        Add("Timor-Leste", 550); Add("Papua New Guinea", 553); Add("Pitcairn", 555); Add("Solomon Islands", 557);
        Add("American Samoa", 559); Add("Samoa", 561); Add("Singapore", 563, 564, 565, 566); Add("Thailand", 567);
        Add("Tonga", 570); Add("Tuvalu", 572); Add("Vietnam", 574); Add("Vanuatu", 576, 577);
        Add("Wallis and Futuna", 578);

        // Africa
        Add("South Africa", 601); Add("Angola", 603); Add("Algeria", 605); Add("Saint Paul and Amsterdam", 607);
        Add("Ascension", 608); Add("Burundi", 609); Add("Benin", 610); Add("Botswana", 611);
        Add("Central African Republic", 612); Add("Cameroon", 613); Add("Congo", 615); Add("Comoros", 616, 620);
        Add("Cabo Verde", 617); Add("Crozet", 618); Add("Côte d'Ivoire", 619); Add("Djibouti", 621);
        Add("Egypt", 622); Add("Ethiopia", 624); Add("Eritrea", 625); Add("Gabon", 626); Add("Ghana", 627);
        Add("Gambia", 629); Add("Guinea-Bissau", 630); Add("Equatorial Guinea", 631); Add("Guinea", 632);
        Add("Burkina Faso", 633); Add("Kenya", 634); Add("Kerguelen", 635); Add("Liberia", 636, 637);
        Add("South Sudan", 638); Add("Libya", 642); Add("Lesotho", 644); Add("Mauritius", 645);
        Add("Madagascar", 647); Add("Mali", 649); Add("Mozambique", 650); Add("Mauritania", 654);
        Add("Malawi", 655); Add("Niger", 656); Add("Nigeria", 657); Add("Namibia", 659); Add("Réunion", 660);
        Add("Rwanda", 661); Add("Sudan", 662); Add("Senegal", 663); Add("Seychelles", 664);
        Add("Saint Helena", 665); Add("Somalia", 666); Add("Sierra Leone", 667); Add("São Tomé and Príncipe", 668);
        Add("Eswatini", 669); Add("Chad", 670); Add("Togo", 671); Add("Tunisia", 672); Add("Tanzania", 674, 677);
        Add("Uganda", 675); Add("DR Congo", 676); Add("Zambia", 678); Add("Zimbabwe", 679);

        // South America
        Add("Argentina", 701); Add("Brazil", 710); Add("Bolivia", 720); Add("Chile", 725); Add("Colombia", 730);
        Add("Ecuador", 735); Add("Falkland Islands", 740); Add("French Guiana", 745); Add("Guyana", 750);
        Add("Paraguay", 755); Add("Peru", 760); Add("Suriname", 765); Add("Uruguay", 770); Add("Venezuela", 775);

        return d.ToFrozenDictionary();
    }
}
