using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyScan.Imaging;
using MyScan.Scanner;

namespace MyScan.Receipts;

/// <summary>
/// Reads receipt fields with a local vision-language model run by a llama.cpp server
/// (<see cref="LlamaServer"/>). The model sees the page image, which lets it read checkmarks and
/// handwritten tips, plus the OCR text as a hint. Output is constrained to a JSON schema.
/// The model files are found or downloaded by <see cref="ModelStore"/>; Ollama itself is not used.
/// </summary>
public sealed class ReceiptVision(string model)
{
    public const string DefaultModel = "qwen3.6:27b";

    /// <summary>Longest image side sent to the model; receipts stay legible well below scan resolution.</summary>
    private const int MaxImageSide = 2560;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    // One server for the session: the model loads on the first receipt and stays loaded until MyScan exits.
    private static readonly object ServerLock = new();
    private static LlamaServer? _server;
    private static string? _serverModel;

    public string Model => model;

    /// <summary>
    /// True if the llama.cpp server and the model are on disk or can be downloaded.
    /// Does not load or download anything.
    /// </summary>
    /// <param name="note">Why it's unavailable, or a note such as a pending download.</param>
    public bool IsAvailable(out string note)
    {
        note = "";
        if (LlamaRuntime.Skipped && !LlamaRuntime.TryFind(out _))
        {
            note = "llama.cpp isn't installed; MyScan offers it at the next start";
            return false;
        }
        bool haveModel = ModelStore.TryFind(model, out _, out _);
        if (!haveModel && !ModelStore.CanDownload(model))
        {
            note = $"model '{model}' is not in {ModelStore.Folder} or Ollama's store";
            return false;
        }

        var downloads = new List<string>();
        if (!LlamaRuntime.TryFind(out _)) downloads.Add($"{LlamaRuntime.Describe()} ({LlamaRuntime.DownloadSize / 1e6:0} MB)");
        if (!haveModel) downloads.Add($"the model ({ModelStore.DownloadSize(model) / 1e9:0.0} GB)");
        if (downloads.Count > 0) note = $"downloads {string.Join(" and ", downloads)} on the first receipt";
        return true;
    }

    /// <summary>
    /// True if the llama.cpp server and the model files are on disk. Otherwise starts downloading
    /// what's missing in the background (when it's downloadable) and returns false with a status line.
    /// </summary>
    public bool TryPrepare(Action<string>? log, out string status)
    {
        status = "";
        bool haveModel = ModelStore.TryFind(model, out _, out _);
        bool haveServer = LlamaRuntime.TryFind(out _);
        if (haveModel && haveServer) return true;
        if (!haveModel && !ModelStore.CanDownload(model))
        {
            status = $"model '{model}' is not in {ModelStore.Folder} or Ollama's store";
            return false;
        }

        var parts = new List<string>();
        if (!haveServer) parts.Add(LlamaRuntime.EnsureDownloading(log));
        if (!haveModel) parts.Add(ModelStore.EnsureDownloading(model, log));
        status = string.Join("; ", parts);
        return false;
    }

    public ReceiptData Extract(ScannedPage page, IReadOnlyList<string> ocrLines, Action<string>? log = null)
    {
        var json = Ask(page, Prompt + "\n\nOCR text (may contain errors):\n" + string.Join("\n", ocrLines), "receipt", Schema, 512, log);

        return new ReceiptData
        {
            Source = "vision",
            Merchant = Str(json, "merchant"),
            Location = Str(json, "location"),
            Date = Str(json, "date"),
            Time = Str(json, "time"),
            Subtotal = Num(json, "subtotal"),
            Tax = Num(json, "tax"),
            Total = Num(json, "total"),
            Tip = Num(json, "tip"),
            TotalWithTip = Num(json, "total_with_tip"),
            CardLast4 = Str(json, "card_last4"),
            Currency = Str(json, "currency"),
            Category = Str(json, "category") is { } c && ReceiptData.Categories.Contains(c) ? c : null,
        };
    }

    private JsonObject Ask(ScannedPage page, string text, string schemaName, string schema, int maxTokens, Action<string>? log)
    {
        var baseUrl = Server().EnsureStarted(log);

        var request = new JsonObject
        {
            ["temperature"] = 0,
            ["max_tokens"] = maxTokens,
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = schemaName, ["schema"] = JsonNode.Parse(schema) },
            },
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject
                            {
                                ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(EncodeForModel(page)),
                            },
                        },
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = text,
                        },
                    },
                },
            },
        };

        using var response = Http.PostAsJsonAsync($"{baseUrl}/v1/chat/completions", request).GetAwaiter().GetResult();
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"llama-server returned {(int)response.StatusCode}: {body}");

        var content = JsonNode.Parse(body)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>()
            ?? throw new InvalidOperationException("llama-server response had no message content.");
        return JsonNode.Parse(content)!.AsObject();
    }

    private const string Prompt =
        """
        Extract the transaction details from this scanned receipt. The image is the source of truth;
        use the OCR text only to help read small print.
        - merchant: the business name alone, without its branch or location: IKEA, IN-N-OUT BURGER,
          UNIQLO, 현대백화점, スシロー. Not a table, check, or order number.
          - Where to look: the name is often a large logo at the top (e.g. スシロー). Use the name
            customers know, not the operating company (에프알엘코리아(주), 한무쇼핑(주), SA DE CV, Inc.).
          - Spelling: copy the name as the image shows it. The OCR text often swaps similar-looking
            characters (아/이, 어/여, ー/一, 0/O); when it disagrees with the image, follow the image.
          - Leave out words for a counter or department of the business (チケット売場, ticket office,
            매표소, 売店): Tokyo Tower's ticket booth is TOKYO TOWER (or 東京タワー).
          - Malls and department stores: when a mall or department store prints the receipt for a
            store or brand counter inside it, the merchant is that store or brand, e.g. the name on a
            Korean 매장: or 계산: line or a Japanese テナント/店舗 line: merchant 강남교자, not 스타필드
            or Starfield; merchant 오니츠카타이거 (계산: 오니츠카타이거), not 롯데쇼핑 or LOTTE. If that
            line is unreadable, the store name is often printed again after the cashier number
            (캐셔No:510001 store-name). Only when no store or brand is printed is the department
            store itself the merchant, by its customer name: 롯데백화점 (printed as 롯데쇼핑(주)),
            현대백화점 (printed as 한무쇼핑(주)).
          - Korean card slips (매출전표): the merchant is the first line of the merchant block below the
            title, next to the business number (e.g. 726-03-01548); the line below it is the owner's
            name, not the merchant.
          - Never give the branch as the merchant. If the name itself is worn or unreadable, use null;
            do not use a fragment.
        - location: the branch or place that tells this store apart from others of the same business,
          or null: Emeryville, MILPITAS, 스타필드 코엑스몰점, 무역센터점, aune有楽町店, 芝大門店. A line
          ending in 店 or 점 is usually the branch. For a store inside a mall or department store, the
          location is the mall or department store with its branch (스타필드 코엑스몰, 롯데백화점
          잠실점, 현대백화점 무역센터점). A store number or place printed on its own line under the name is the
          branch (Costco's "Richmond #482"). Null when the only candidate is in the street address
          lines, or is the merchant's own name again (店舗名:東京タワー on Tokyo Tower's receipt is
          not a branch).
        - date: transaction date as YYYY-MM-DD. time: transaction time as 24-hour HH:MM;
          when both an order time (Ordered:) and a payment time are printed, use the payment time.
          Korean and Japanese receipts print the year first: 26/11/23 or 26-11-23 is 2026-11-23.
        - subtotal, tax, total: printed amounts; total is the amount before any tip. Subtotal is only
          a printed subtotal line: never add up the items yourself, and leave it null if there is none.
          On a card or signature slip that only shows one amount, that is the total; leave subtotal
          and tax null. Some receipts list Subtotal, Tax and Tip and then a Total that already includes
          the tip. On those, total is the amount before the tip (subtotal plus tax), total_with_tip is
          the printed Total, and the tip must not be added again.
          Korean receipts: subtotal is the pre-tax amount line (과세물품가액, 부가세물품가액, 공급가액 or 과세상품금액),
          tax is 부가세 or 부가가치세, total is 합계 or 결제금액; 소계 there usually already includes the
          tax, so it is not the subtotal. Japanese receipts: total is 合計; tax is 消費税 (or 内税, the
          tax included in prices); subtotal is the pre-tax amount (外税 receipts' 小計, or a 税抜 line),
          and null on 内税 receipts that print no pre-tax amount.
          Won and yen have no cents: 65,000 is sixty-five thousand.
        - tip: the tip the customer chose. If one of several printed tip options is checked, circled
          or marked, use that option's tip amount. If a tip is handwritten, read it. Null if no tip
          was chosen or written.
        - total_with_tip: the final amount including the tip (handwritten, or the marked option's
          total). Null if there is no tip. On slips with "+ Tip: ____" and "= Total: ____" lines,
          people often leave the tip line blank and only write the final amount on the Total line:
          that handwritten amount is total_with_tip, and the tip is the difference.
        - card_last4: the last four digits of the payment card number. Card numbers are usually
          masked except those four (XXXX9680 gives 9680). Null if the last four digits are not all
          printed, e.g. 41472025****968*, where the final digit is masked.
          currency: ISO code, e.g. USD, KRW, JPY.
        - category: the kind of business, judged from the merchant and the items bought:
          restaurant (restaurants, cafes, bars, fast food, food delivery);
          grocery (supermarkets, ethnic and specialty food markets, butchers, bakeries selling groceries);
          home_improvement (hardware stores, lumber and building supply, garden centers, paint);
          medical (doctors, dentists, hospitals, labs, vision care, prescriptions);
          general_retail (department, clothing, electronics, pharmacy or drugstore purchases that
          are not prescriptions, online and general merchandise stores);
          other (gas, parking, travel, utilities, services, anything else).
        Use null for anything not present. Do not guess.
        """;

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "merchant": { "type": ["string", "null"] },
            "location": { "type": ["string", "null"] },
            "date": { "type": ["string", "null"] },
            "time": { "type": ["string", "null"] },
            "subtotal": { "type": ["number", "null"] },
            "tax": { "type": ["number", "null"] },
            "total": { "type": ["number", "null"] },
            "tip": { "type": ["number", "null"] },
            "total_with_tip": { "type": ["number", "null"] },
            "card_last4": { "type": ["string", "null"] },
            "currency": { "type": ["string", "null"] },
            "category": { "enum": ["restaurant", "general_retail", "home_improvement", "grocery", "medical", "other"] }
          },
          "required": ["merchant", "location", "date", "time", "subtotal", "tax", "total", "tip", "total_with_tip", "card_last4", "currency", "category"]
        }
        """;

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static decimal? Num(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<decimal>(out var d) ? Math.Round(d, 2) : null;

    private LlamaServer Server()
    {
        lock (ServerLock)
        {
            if (_server != null && _serverModel == model) return _server;
            if (!ModelStore.TryFind(model, out var weights, out var projector))
                throw new InvalidOperationException($"model '{model}' is not in {ModelStore.Folder} or Ollama's store");
            if (!LlamaRuntime.TryFind(out var exe))
                throw new InvalidOperationException($"llama.cpp is not installed in {LlamaRuntime.Folder}");
            _server?.Stop(); // only one model in VRAM at a time
            _server = new LlamaServer(exe, weights, projector);
            _serverModel = model;
            return _server;
        }
    }

    private static byte[] EncodeForModel(ScannedPage page)
    {
        double scale = Math.Min(1.0, (double)MaxImageSide / Math.Max(page.Width, page.Height));
        return JpegEncoder.Encode(page, scale, quality: 85);
    }
}
