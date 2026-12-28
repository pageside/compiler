namespace Pageside.Compiler;

/// <summary>What the browser knows about elements and attributes, as SolidJS sees it.</summary>
internal static class Html
{
    public const string Xlink = "http://www.w3.org/1999/xlink", Xml = "http://www.w3.org/XML/1998/namespace";

    /// <summary>They are there or not, and have no value.</summary>
    public static readonly HashSet<string> BooleanAttributes = Set("""
        allowfullscreen async alpha autofocus autoplay checked controls default disabled formnovalidate hidden indeterminate inert ismap loop
        multiple muted nomodule novalidate open playsinline readonly required reversed seamless selected adauctionheaders browsingtopics
        credentialless defaultchecked defaultmuted defaultselected defer disablepictureinpicture disableremoteplayback preservespitch
        shadowrootclonable shadowrootcustomelementregistry shadowrootdelegatesfocus shadowrootserializable sharedstoragewritable
        """);

    /// <summary>What is set as a property of the element, and not as an attribute.</summary>
    public static readonly HashSet<string> Properties =
    [
        .. Set("""
            className value readOnly noValidate formNoValidate isMap noModule playsInline adAuctionHeaders allowFullscreen browsingTopics
            defaultChecked defaultMuted defaultSelected disablePictureInPicture disableRemotePlayback preservesPitch shadowRootClonable
            shadowRootCustomElementRegistry shadowRootDelegatesFocus shadowRootSerializable sharedStorageWritable
            """),
        .. BooleanAttributes,
    ];

    /// <summary>What is inside an element, written as a property.</summary>
    public static readonly HashSet<string> ContentProperties = Set("innerHTML textContent innerText children");

    /// <summary>One listener for the whole page is enough for these.</summary>
    public static readonly HashSet<string> DelegatedEvents = Set("""
        beforeinput click dblclick contextmenu focusin focusout input keydown keyup mousedown mousemove mouseout mouseover mouseup pointerdown
        pointermove pointerout pointerover pointerup touchend touchmove touchstart
        """);

    /// <summary>What can be before a colon in an attribute, and tells how to set it.</summary>
    public static readonly HashSet<string> Prefixes = Set("class on oncapture style use prop attr bool");

    public static readonly HashSet<string> VoidElements = Set("area base br col embed hr img input keygen link menuitem meta param source track wbr");

    public static readonly HashSet<string> SvgElements = Set("""
        altGlyph altGlyphDef altGlyphItem animate animateColor animateMotion animateTransform circle clipPath color-profile cursor defs desc
        ellipse feBlend feColorMatrix feComponentTransfer feComposite feConvolveMatrix feDiffuseLighting feDisplacementMap feDistantLight
        feDropShadow feFlood feFuncA feFuncB feFuncG feFuncR feGaussianBlur feImage feMerge feMergeNode feMorphology feOffset fePointLight
        feSpecularLighting feSpotLight feTile feTurbulence filter font font-face font-face-format font-face-name font-face-src font-face-uri
        foreignObject g glyph glyphRef hkern image line linearGradient marker mask metadata missing-glyph mpath path pattern polygon polyline
        radialGradient rect set stop svg switch symbol text textPath tref tspan use view vkern
        """);

    public static readonly HashSet<string> MathElements = Set("""
        annotation annotation-xml maction math menclose merror mfenced mfrac mi mmultiscripts mn mo mover mpadded mphantom mprescripts mroot mrow
        ms mspace msqrt mstyle msub msubsup msup mtable mtd mtext mtr munder munderover semantics
        """);

    /// <summary>What is in these is HTML again.</summary>
    public static readonly HashSet<string> MathTextElements = Set("mi mo mn ms mtext");

    public static readonly HashSet<string> InlineElements = Set("""
        a abbr acronym b bdi bdo big br button canvas cite code data datalist del dfn em embed i iframe img input ins kbd label map mark meter
        noscript object output picture progress q ruby s samp script select slot small span strong sub sup svg template textarea time u tt var
        video
        """);

    public static readonly HashSet<string> BlockElements = Set("""
        address article aside blockquote dd details dialog div dl dt fieldset figcaption figure footer form h1 h2 h3 h4 h5 h6 header hgroup hr li
        main menu nav ol p pre section table ul
        """);

    /// <summary>The browser doesn't end these by itself where another one begins.</summary>
    public static readonly HashSet<string> ClosedElements =
        Set("title style a strong small b u i em s code object table button textarea select iframe script noscript template fieldset");

    /// <summary>The properties that have another name than the attribute, and the elements that have them.</summary>
    private static readonly Dictionary<string, (string Property, HashSet<string> Elements)> s_properties = new()
    {
        ["novalidate"] = ("noValidate", ["form"]),
        ["formnovalidate"] = ("formNoValidate", ["button", "input"]),
        ["ismap"] = ("isMap", ["img"]),
        ["nomodule"] = ("noModule", ["script"]),
        ["playsinline"] = ("playsInline", ["video"]),
        ["readonly"] = ("readOnly", ["input", "textarea"]),
        ["adauctionheaders"] = ("adAuctionHeaders", ["iframe"]),
        ["allowfullscreen"] = ("allowFullscreen", ["iframe"]),
        ["browsingtopics"] = ("browsingTopics", ["img"]),
        ["defaultchecked"] = ("defaultChecked", ["input"]),
        ["defaultmuted"] = ("defaultMuted", ["audio", "video"]),
        ["defaultselected"] = ("defaultSelected", ["option"]),
        ["disablepictureinpicture"] = ("disablePictureInPicture", ["video"]),
        ["disableremoteplayback"] = ("disableRemotePlayback", ["audio", "video"]),
        ["preservespitch"] = ("preservesPitch", ["audio", "video"]),
        ["shadowrootclonable"] = ("shadowRootClonable", ["template"]),
        ["shadowrootdelegatesfocus"] = ("shadowRootDelegatesFocus", ["template"]),
        ["shadowrootserializable"] = ("shadowRootSerializable", ["template"]),
        ["sharedstoragewritable"] = ("sharedStorageWritable", ["iframe", "img"]),
    };

    public static string PropertyOf(string name, string element) => name == "class" ? "className"
        : s_properties.TryGetValue(name, out var property) && property.Elements.Contains(element) ? property.Property : name;

    /// <summary>React's names for attributes.</summary>
    public static string AttributeOf(string name) => name switch { "className" => "class", "htmlFor" => "for", _ => name };

    public static string Escape(string text, bool isAttribute = false) =>
        text.Replace("&", "&amp;").Replace(isAttribute ? "\"" : "<", isAttribute ? "&quot;" : "&lt;");

    private static HashSet<string> Set(string names) => [.. names.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)];
}
