pub const CLIENT_ID: &str = "34a02cf8f4414e29b15921876da36f9a";
pub const OAUTH_URL: &str =
    "https://account-public-service-prod.ol.epicgames.com/account/api/oauth/token";
pub const EXCHANGE_URL: &str =
    "https://account-public-service-prod.ol.epicgames.com/account/api/oauth/exchange";
pub const DEVICE_AUTHORIZATION_URL: &str =
    "https://account-public-service-prod.ol.epicgames.com/account/api/oauth/deviceAuthorization";
pub const DEVICE_AUTH_CREATE_URL_PREFIX: &str =
    "https://account-public-service-prod.ol.epicgames.com/account/api/public/account/";
pub const DEVICE_AUTH_CREATE_URL_SUFFIX: &str = "/deviceAuth";
pub const LAUNCHER_OAUTH_BASIC: &str =
    "MzRhMDJjZjhmNDQxNGUyOWIxNTkyMTg3NmRhMzZmOWE6ZGFhZmJjY2M3Mzc3NDUwMzlkZmZlNTNkOTRmYzc2Y2Y=";
pub const DEVICE_OAUTH_BASIC: &str =
    "OThmN2U0MmMyZTNhNGY4NmE3NGViNDNmYmI0MWVkMzk6MGEyNDQ5YTItMDAxYS00NTFlLWFmZWMtM2U4MTI5MDFjNGQ3";
pub const FORTNITE_PC_OAUTH_BASIC: &str =
    "ZWM2ODRiOGM2ODdmNDc5ZmFkZWEzY2IyYWQ4M2Y1YzY6ZTFmMzFjMjExZjI4NDEzMTg2MjYyZDM3YTEzZmM4NGQ=";
pub const FORTNITE_DEPLOYMENT_ID: &str = "62a9473a2dca46b29ccf17577fcf42d7";
pub const EOS_AUTH_URL: &str = "https://api.epicgames.dev/auth/v1/oauth/token";
pub const EOS_LOCKER_BASE_URL: &str = "https://fngw-svc-gc-livefn.ol.epicgames.com/api/locker/v4";

pub const MANIFEST_CATALOG_URL: &str = "https://launcher-public-service-prod06.ol.epicgames.com/launcher/api/public/assets/v2/platform/Windows/namespace/fn/catalogItem/4fe75bbc5a674f4f9b356b5c90567da5/app/Fortnite/label/Live";
pub const LIBRARY_ITEMS_URL: &str =
    "https://library-service.live.use1a.on.epicgames.com/library/api/public/items?includeMetadata=true";
pub const WINDOWS_ASSETS_URL: &str =
    "https://launcher-public-service-prod06.ol.epicgames.com/launcher/api/public/assets/Windows?label=Live";
pub const CATALOG_BULK_BASE_URL: &str =
    "https://catalog-public-service-prod06.ol.epicgames.com/catalog/api/shared/namespace";
pub const USER_AGENT: &str = "EpicGamesLauncher/14.0.8-22004686+++Portal+Release-Live";
pub const AES_URL: &str = "https://uedb.dev/svc/api/v1/fortnite/aes";
pub const LIGHTSWITCH_URL: &str = "https://lightswitch-public-service-prod.ol.epicgames.com/lightswitch/api/service/bulk/status?serviceId=Fortnite";
pub const EPIC_STATUS_URL: &str = "https://status.epicgames.com/api/v2/summary.json";

pub const ALT_CDNS: &[&str] = &[
    "https://egs-cloudfront-chunks.epicgamescdn.com/Builds/Fortnite/CloudDir",
    "https://egdownload.fastly-edge.com/Builds/Fortnite/CloudDir",
    "https://epicgames-download1.akamaized.net/Builds/Fortnite/CloudDir",
];

pub const IAS_HOSTS: &[&str] = &[
    "https://egdownload.fastly-edge.com",
    "https://epicgames-download1.akamaized.net",
    "https://egs-cloudfront-chunks.epicgamescdn.com",
];

pub const SPACE_MARGIN: u64 = 256 * 1024 * 1024;
pub const IGNORED_DIRS: &[&str] = &[".fnupdater", ".egstore"];
pub const GAME_SHIPPING_REL: &str = "FortniteGame/Binaries/Win64/FortniteClient-Win64-Shipping.exe";

pub const LAUNCH_EXE_REL_CANDIDATES: &[&str] = &[
    "FortniteGame/Binaries/Win64/FortniteBootstrapper.exe",
    "FortniteGame/Binaries/Win64/FortniteLauncher.exe",
    "FortniteGame/Binaries/Win64/FortniteClient-Win64-Shipping_EAC_EOS.exe",
];

pub const GAME_PROCESS_NAMES: &[&str] = &[
    "fortniteclient-win64-shipping.exe",
    "fortniteclient-win64-shipping_eac_eos.exe",
    "fortnitelauncher.exe",
    "fortnitebootstrapper.exe",
];

pub const BASE_TAGS: &[&str] = &[
    "Startup",
    "FrontEnd",
    "Encrypted",
    "Globals",
    "DefaultGameplayChunk",
    "UnusedOldEarlyStartupPatcherChunk",
    "CosmeticPreInstall",
    "FatCosmo",
    "GFP_BaseInstallRoot",
    "GFP_BRCosmetics",
    "GFP_BRCosmeticsInstallOnDemand",
    "GFP_BRCosmeticsInstallOnDemandFat",
    "GFP_CreativeRoot",
    "GFP_BRRoot",
    "GFP_Sparks",
    "GFP_BlitzRoot",
    "FortniteBR",
    "FortniteCatchAll",
    "FNOne",
    "Langde",
    "Langfr",
    "Langpl",
    "Langru",
    "FortniteBRSharedIAD_DisableSharedIAD",
    "FortniteBRSharedIAD_EnableSharedIAD",
    "GFP_BlitzRootSharedIAD_DisableSharedIAD",
    "GFP_BlitzRootSharedIAD_EnableSharedIAD",
    "GFP_CreativeRootCreativeIAD_DisableCreativeIAD",
    "GFP_CreativeRootCreativeIAD_EnableCreativeIAD",
];

pub const OPTIONAL_PLACEHOLDER_TAGS: &[&str] = &[
    "CosmeticPreInstallOptional",
    "DefaultGameplayChunkOptional",
    "EncryptedOptional",
    "FNOneOptional",
    "FatCosmoOptional",
    "FortniteBRHighOptionalInstallPlaceholder",
    "FortniteBROnDemandOptional",
    "FortniteBROptional",
    "FortniteCatchAllOptional",
    "FrontEndOptional",
    "GFP_BRCosmeticsOptional",
    "GFP_BRRootOptional",
    "GFP_BaseInstallRootOptional",
    "GFP_BlitzRootOptional",
    "GFP_CreativeRootOptional",
    "GFP_JunoRootOptional",
    "GFP_SaveTheWorldRootOptional",
    "GFP_SparksOptional",
    "LangdeOptional",
    "Langes419Optional",
    "LangesESOptional",
    "LangfrOptional",
    "LangitOptional",
    "LangplOptional",
    "LangruOptional",
    "LangzhCNOptional",
    "StartupOptional",
];

pub struct ComponentDef {
    pub id: &'static str,
    pub name: &'static str,
    pub description: &'static str,
    pub category: &'static str,
    pub required: bool,
    pub default: bool,
    pub tags: &'static [&'static str],
    pub includes: &'static [&'static str],
}

pub const COMPONENT_DEFS: &[ComponentDef] = &[
    ComponentDef {
        id: "core",
        name: "Fortnite Core and Battle Royale",
        description: "Common files required to play Fortnite plus the entirety of Battle Royale, Creative, Festival, and Blitz.",
        category: "Core Game",
        required: true,
        default: true,
        tags: BASE_TAGS,
        includes: &[],
    },
    ComponentDef {
        id: "high_assets",
        name: "High Quality Assets (Streamed by default)",
        description: "High quality textures are streamed on demand by default. To reduce downloads during gameplay, they can optionally be installed.",
        category: "Visual Quality",
        required: false,
        default: false,
        tags: &[
            "FortniteBRHighOptionalInstall",
            "CosmeticPreInstallOptional",
            "DefaultGameplayChunkOptional",
            "EncryptedOptional",
            "FNOneOptional",
            "FatCosmoOptional",
            "FortniteBRHighOptionalInstallPlaceholder",
            "FortniteBROnDemandOptional",
            "FortniteBROptional",
            "FortniteCatchAllOptional",
            "FrontEndOptional",
            "GFP_BRCosmeticsOptional",
            "GFP_BRRootOptional",
            "GFP_BaseInstallRootOptional",
            "GFP_BlitzRootOptional",
            "GFP_CreativeRootOptional",
            "GFP_JunoRootOptional",
            "GFP_SaveTheWorldRootOptional",
            "GFP_SparksOptional",
            "LangdeOptional",
            "Langes419Optional",
            "LangesESOptional",
            "LangfrOptional",
            "LangitOptional",
            "LangplOptional",
            "LangruOptional",
            "LangzhCNOptional",
            "StartupOptional",
        ],
        includes: &[],
    },
    ComponentDef {
        id: "epic_assets",
        name: "Epic Quality Assets (Streamed by default)",
        description: "Epic quality textures are streamed on demand by default. To reduce downloads during gameplay, they can optionally be installed. Enabling this also includes High Quality Assets.",
        category: "Visual Quality",
        required: false,
        default: false,
        tags: &["FortniteBREpicOptionalInstall"],
        includes: &["high_assets"],
    },
    ComponentDef {
        id: "stw",
        name: "Save the World",
        description: "Optional co-op PvE campaign mode including dedicated maps, missions, and cinematics (GFP_SaveTheWorldRoot).",
        category: "Game Modes",
        required: false,
        default: false,
        tags: &["GFP_SaveTheWorldRoot"],
        includes: &[],
    },
    ComponentDef {
        id: "juno",
        name: "LEGO Fortnite",
        description: "Optional LEGO Fortnite crafting and survival experience assets (GFP_JunoRoot / pakchunk60).",
        category: "Game Modes",
        required: false,
        default: false,
        tags: &["GFP_JunoRoot"],
        includes: &[],
    },
    ComponentDef {
        id: "br_ondemand",
        name: "Pre-downloaded Streamed Cosmetics",
        description: "Full archive of Battle Royale cosmetics and streamed assets (FortniteBROnDemand / pakchunk100ondemand). Excluded by default to save disk space.",
        category: "Streaming & Storage",
        required: false,
        default: false,
        tags: &["FortniteBROnDemand"],
        includes: &[],
    },
    ComponentDef {
        id: "on_demand_toc",
        name: "On-Demand Quality Streaming Metadata",
        description: "Lightweight table-of-contents (.uondemandtoc) files for streaming High and Epic textures dynamically during gameplay.",
        category: "Streaming & Storage",
        required: false,
        default: false,
        tags: &["FortniteBREpicOnDemand", "FortniteBRHighOnDemand"],
        includes: &[],
    },
    ComponentDef {
        id: "extra_langs",
        name: "Additional Language Placeholders",
        description: "Optional tag placeholder files for Spanish (LATAM/ES), Italian, and Simplified Chinese.",
        category: "Languages",
        required: false,
        default: false,
        tags: &["Langes419", "LangesES", "Langit", "LangzhCN"],
        includes: &[],
    },
];

pub fn tag_description(tag: &str) -> &'static str {
    match tag {
        "Startup" => "Core engine startup archives (pakchunk0)",
        "FrontEnd" => "Lobby, menus, and frontend UI (pakchunk20)",
        "Encrypted" => "Encrypted seasonal / encrypted event pakchunks",
        "Globals" => "Global IoStore tables (global.ucas/utoc)",
        "DefaultGameplayChunk" => "Shared core gameplay archive (pakchunk10)",
        "UnusedOldEarlyStartupPatcherChunk" => "Legacy early startup patcher chunk",
        "CosmeticPreInstall" => "Pre-installed core cosmetics (pakchunk32)",
        "FatCosmo" => "Shared cosmetic bundle archive (pakchunk29)",
        "GFP_BaseInstallRoot" => "Base game feature plugin root (pakchunk30)",
        "GFP_BRCosmetics" => "Battle Royale cosmetic core (pakchunk100)",
        "GFP_BRCosmeticsInstallOnDemand" => "BR cosmetics on-demand metadata TOC",
        "GFP_BRCosmeticsInstallOnDemandFat" => "BR cosmetics high-density IAD archive",
        "GFP_CreativeRoot" => "Fortnite Creative core assets (pakchunk13)",
        "GFP_BRRoot" => "Battle Royale core plugin (pakchunk50)",
        "GFP_Sparks" => "Fortnite Festival / Sparks core (pakchunk80)",
        "GFP_BlitzRoot" => "Blitz Royale core assets (pakchunk35)",
        "FortniteBR" => "Battle Royale shared map & gameplay (pakchunk40)",
        "FortniteCatchAll" => "Binaries, CEF, EasyAntiCheat, and catch-all files",
        "FNOne" => "Unified Fortnite core plugin (pakchunk90)",
        "GFP_SaveTheWorldRoot" => "Save the World PvE campaign (pakchunk11)",
        "GFP_JunoRoot" => "LEGO Fortnite mode (pakchunk60)",
        "FortniteBROnDemand" => "Full streamed BR cosmetics archive",
        "FortniteBREpicOptionalInstall" => "Epic Quality Assets (offline install)",
        "FortniteBRHighOptionalInstall" => "High Quality Assets (offline install)",
        "FortniteBREpicOnDemand" => "Epic Quality streaming metadata TOCs",
        "FortniteBRHighOnDemand" => "High Quality streaming metadata TOCs",
        "Langde" => "German language placeholder",
        "Langfr" => "French language placeholder",
        "Langpl" => "Polish language placeholder",
        "Langru" => "Russian language placeholder",
        "Langes419" => "Spanish (Latin America) placeholder",
        "LangesES" => "Spanish (Spain) placeholder",
        "Langit" => "Italian language placeholder",
        "LangzhCN" => "Chinese (Simplified) placeholder",
        t if t.ends_with("Optional") => "Optional texture pack tag placeholder",
        t if t.contains("IAD") => "Shared Install-Asset-Delivery companion tag",
        _ => "",
    }
}
