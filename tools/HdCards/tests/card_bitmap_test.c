/* Synthetic bitmap regression tests. Include the production unit so its private reader is tested.
   No provider DLL, game executable, archive, artwork or other game data is loaded. */
#include "../src/pochd_cards.c"
#include <limits.h>

POCHD_CONFIG g_pochd;
void pochd_log(const char* format, ...) { (void)format; }

typedef struct TEST_BITMAP
{
    BYTE* bytes;
    DWORD size;
    int width, height, seed;
} TEST_BITMAP;

static int g_checks, g_failures;

static void check(BOOL condition, const char* name)
{
    g_checks++;
    if (!condition) { g_failures++; printf("FAILED: %s\n", name); }
}

static void put_word(BYTE* bytes, int offset, WORD value) { memcpy(bytes + offset, &value, sizeof(value)); }
static void put_dword(BYTE* bytes, int offset, DWORD value) { memcpy(bytes + offset, &value, sizeof(value)); }

/* Top-down coordinates, asymmetric in both axes and all channels. Padding is generated separately. */
static void pixel(int x, int y, int seed, BYTE* rgb)
{
    rgb[0] = (BYTE)((x * 3 + y * 61 + x * x * 7 + seed * 23) % 256);
    rgb[1] = (BYTE)((x * 53 + y * 7 + (x ^ y) * 19 + seed * 5) % 256);
    rgb[2] = (BYTE)((x * 17 + y * 29 + x * y * 3 + seed * 11) % 256);
}

static TEST_BITMAP make_bitmap(int width, int height, int seed, DWORD dib_size, DWORD gap)
{
    TEST_BITMAP bitmap;
    DWORD stride = ((DWORD)width * 3 + 3) / 4 * 4;
    DWORD offset = 14 + dib_size + gap;
    int y, x;
    bitmap.size = offset + stride * height;
    bitmap.bytes = (BYTE*)calloc(bitmap.size, 1);
    bitmap.width = width; bitmap.height = height; bitmap.seed = seed;
    if (!bitmap.bytes) { fprintf(stderr, "Cannot allocate synthetic bitmap\n"); exit(2); }
    bitmap.bytes[0] = 'B'; bitmap.bytes[1] = 'M';
    put_dword(bitmap.bytes, 2, bitmap.size);
    put_dword(bitmap.bytes, 10, offset);
    put_dword(bitmap.bytes, 14, dib_size);
    put_dword(bitmap.bytes, 18, (DWORD)width);
    put_dword(bitmap.bytes, 22, (DWORD)height);
    put_word(bitmap.bytes, 26, 1);
    put_word(bitmap.bytes, 28, 24);
    put_dword(bitmap.bytes, 34, stride * height);
    for (y = 0; y < height; y++)
    {
        BYTE* row = bitmap.bytes + offset + (height - 1 - y) * stride;
        for (x = 0; x < width; x++)
        {
            BYTE rgb[3];
            pixel(x, y, seed, rgb);
            row[x * 3] = rgb[2]; row[x * 3 + 1] = rgb[1]; row[x * 3 + 2] = rgb[0];
        }
        for (x = width * 3; x < (int)stride; x++) row[x] = (BYTE)(128 + (y * 13 + x + seed) % 127);
    }
    return bitmap;
}

/* Independent oracle: visit each cell's mathematically derived rectangle in the generated image,
   without reading BMP rows or using the production pixel-to-cell mapping or bit masks. */
static void expected_signature(const TEST_BITMAP* bitmap, BYTE* signature)
{
    int cy, cx, x, y, channel;
    for (cy = 0; cy < 8; cy++)
    {
        int first_y = (cy * bitmap->height + 7) / 8;
        int last_y = ((cy + 1) * bitmap->height + 7) / 8;
        for (cx = 0; cx < 6; cx++)
        {
            unsigned long totals[3] = { 0, 0, 0 };
            int first_x = (cx * bitmap->width + 5) / 6;
            int last_x = ((cx + 1) * bitmap->width + 5) / 6;
            int count = (last_x - first_x) * (last_y - first_y);
            for (y = first_y; y < last_y; y++)
            {
                for (x = first_x; x < last_x; x++)
                {
                    BYTE rgb[3];
                    pixel(x, y, bitmap->seed, rgb);
                    for (channel = 0; channel < 3; channel++)
                    {
                        unsigned value = rgb[channel] / (channel == 1 ? 4 : 8);
                        totals[channel] += channel == 1 ? value * 4 + value / 16 : value * 8 + value / 4;
                    }
                }
            }
            for (channel = 0; channel < 3; channel++)
                signature[(cy * 6 + cx) * 3 + channel] = (BYTE)(totals[channel] / count);
        }
    }
}

static DWORD signature_hash(const BYTE* signature)
{
    DWORD hash = 2166136261u;
    int i;
    for (i = 0; i < SIGNATURE_BYTES; i++) hash = (hash ^ signature[i]) * 16777619u;
    return hash;
}

static void valid_bitmap(int width, int height, int seed, DWORD dib_size, DWORD gap, BOOL zero_image_size)
{
    TEST_BITMAP bitmap = make_bitmap(width, height, seed, dib_size, gap);
    BYTE actual[SIGNATURE_BYTES], expected[SIGNATURE_BYTES];
    BOOL accepted;
    char name[160];
    if (zero_image_size) put_dword(bitmap.bytes, 34, 0); /* BI_RGB permits an unspecified image size. */
    memset(actual, 0xCD, sizeof(actual));
    expected_signature(&bitmap, expected);
    DETAIL detail = { 0 };
    accepted = signature_from_bmp(bitmap.bytes, bitmap.size, height == 290 ? 200 : 50, height, actual, &detail);
    check(detail.width == width, "fine signature uses actual width");
    sprintf(name, "%dx%d seed %d DIB %lu gap %lu accepted", width, height, seed, dib_size, gap);
    check(accepted, name);
    sprintf(name, "%dx%d seed %d entire signature equals independent oracle", width, height, seed);
    check(accepted && memcmp(actual, expected, sizeof(actual)) == 0, name);
    /* Fixed fingerprints of the original reader's standard-width results, also checked by the oracle. */
    if (width == 200 && seed == 11) check(signature_hash(actual) == 0x24656983u, "200x290 original signature is unchanged");
    if (width == 50 && seed == 37) check(signature_hash(actual) == 0x27B7017Eu, "50x72 original signature is unchanged");
    free(bitmap.bytes);
}

/* Put exactly size readable bytes immediately before a no-access page. A truncated input cannot
   accidentally pass because a heap allocator happened to provide readable memory after it. */
static void rejected_bytes(const BYTE* bytes, DWORD size, int width, int height, const char* name)
{
    SYSTEM_INFO info;
    BYTE* allocation;
    BYTE* guarded;
    BYTE actual[SIGNATURE_BYTES], untouched[SIGNATURE_BYTES];
    DWORD protection;
    SIZE_T readable, allocation_size;
    BOOL accepted;
    GetSystemInfo(&info);
    readable = ((SIZE_T)size + info.dwPageSize - 1) / info.dwPageSize * info.dwPageSize;
    if (!readable) readable = info.dwPageSize;
    allocation_size = readable + info.dwPageSize;
    allocation = (BYTE*)VirtualAlloc(NULL, allocation_size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!allocation || !VirtualProtect(allocation + readable, info.dwPageSize, PAGE_NOACCESS, &protection))
    { fprintf(stderr, "Cannot allocate guarded test input\n"); exit(2); }
    guarded = allocation + readable - size;
    if (size) memcpy(guarded, bytes, size);
    memset(actual, 0xCD, sizeof(actual)); memset(untouched, 0xCD, sizeof(untouched));
    DETAIL detail = { 0 };
    accepted = signature_from_bmp(guarded, size, width, height, actual, &detail);
    check(!detail.width, "rejected bitmap did not publish a fine signature");
    check(!accepted && memcmp(actual, untouched, sizeof(actual)) == 0, name);
    VirtualFree(allocation, 0, MEM_RELEASE);
}

static void changed_header(TEST_BITMAP* bitmap, int offset, DWORD value, BOOL word, const char* name)
{
    DWORD saved;
    memcpy(&saved, bitmap->bytes + offset, sizeof(saved));
    if (word) put_word(bitmap->bytes, offset, (WORD)value); else put_dword(bitmap->bytes, offset, value);
    rejected_bytes(bitmap->bytes, bitmap->size, bitmap->height == 290 ? 200 : 50, bitmap->height, name);
    put_dword(bitmap->bytes, offset, saved);
}

static void malformed_bitmaps(int width, int height)
{
    TEST_BITMAP bitmap = make_bitmap(width, height, 11, 40, 0);
    int expected_width = height == 290 ? 200 : 50;
    DWORD size;
    BYTE output[SIGNATURE_BYTES];
    for (size = 0; size < 54; size++) rejected_bytes(bitmap.bytes, size, expected_width, height, "truncated fixed header rejected without overread");
    rejected_bytes(bitmap.bytes, 54, expected_width, height, "missing pixels rejected");
    rejected_bytes(bitmap.bytes, bitmap.size - 1, expected_width, height, "one missing payload byte rejected");
    rejected_bytes(bitmap.bytes, bitmap.size - 4, expected_width, height, "truncated last row rejected");
    changed_header(&bitmap, 0, 0, TRUE, "bad magic rejected");
    changed_header(&bitmap, 14, 12, FALSE, "old DIB header rejected");
    changed_header(&bitmap, 14, 39, FALSE, "short DIB header rejected");
    changed_header(&bitmap, 14, 41, FALSE, "DIB overlaps pixel data rejected");
    changed_header(&bitmap, 14, MAXDWORD, FALSE, "overflowing DIB size rejected");
    changed_header(&bitmap, 10, 0, FALSE, "pixel offset before headers rejected");
    changed_header(&bitmap, 10, 53, FALSE, "pixel offset inside DIB rejected");
    changed_header(&bitmap, 10, bitmap.size, FALSE, "pixel offset at end rejected");
    changed_header(&bitmap, 10, bitmap.size + 1, FALSE, "pixel offset past end rejected");
    changed_header(&bitmap, 10, MAXDWORD, FALSE, "overflowing pixel offset rejected");
    changed_header(&bitmap, 18, (DWORD)(expected_width - 2), FALSE, "width two pixels short rejected");
    changed_header(&bitmap, 18, (DWORD)(expected_width + 1), FALSE, "width one pixel wide rejected");
    changed_header(&bitmap, 18, 0, FALSE, "zero width rejected");
    changed_header(&bitmap, 18, MAXDWORD, FALSE, "negative width rejected");
    changed_header(&bitmap, 18, (DWORD)LONG_MAX, FALSE, "huge width rejected");
    changed_header(&bitmap, 18, 0x80000000u, FALSE, "minimum signed width rejected");
    changed_header(&bitmap, 22, (DWORD)(height - 1), FALSE, "wrong height rejected");
    changed_header(&bitmap, 22, 0, FALSE, "zero height rejected");
    changed_header(&bitmap, 22, (DWORD)(-height), FALSE, "top-down height rejected");
    changed_header(&bitmap, 22, (DWORD)LONG_MAX, FALSE, "huge height rejected");
    changed_header(&bitmap, 22, 0x80000000u, FALSE, "minimum signed height rejected");
    changed_header(&bitmap, 26, 0, TRUE, "zero planes rejected");
    changed_header(&bitmap, 26, 2, TRUE, "multiple planes rejected");
    changed_header(&bitmap, 28, 16, TRUE, "16-bit pixels rejected");
    changed_header(&bitmap, 28, 32, TRUE, "32-bit pixels rejected");
    changed_header(&bitmap, 30, BI_RLE8, FALSE, "compressed pixels rejected");
    changed_header(&bitmap, 30, BI_BITFIELDS, FALSE, "bitfield pixels rejected");
    changed_header(&bitmap, 2, 53, FALSE, "declared file size before pixel data rejected");
    changed_header(&bitmap, 2, bitmap.size - 1, FALSE, "declared file size truncates pixels rejected");
    changed_header(&bitmap, 2, bitmap.size + 1, FALSE, "declared file size exceeds buffer rejected");
    changed_header(&bitmap, 34, bitmap.size - 55, FALSE, "declared image size truncates pixels rejected");
    changed_header(&bitmap, 34, bitmap.size, FALSE, "declared image size exceeds payload rejected");
    rejected_bytes(bitmap.bytes, bitmap.size, -1, height, "negative requested width rejected");
    rejected_bytes(bitmap.bytes, bitmap.size, INT_MAX, height, "huge requested width rejected");
    rejected_bytes(bitmap.bytes, bitmap.size, expected_width, -1, "negative requested height rejected");
    rejected_bytes(bitmap.bytes, bitmap.size, expected_width, INT_MAX, "huge requested height rejected");
    rejected_bytes(bitmap.bytes, bitmap.size, width, height == 290 ? 72 : 290, "mixed size class rejected");
    check(!signature_from_bmp(NULL, bitmap.size, expected_width, height, output, NULL), "null bitmap rejected");
    check(!signature_from_bmp(bitmap.bytes, bitmap.size, expected_width, height, NULL, NULL), "null output rejected");
    free(bitmap.bytes);
}

/* Force a grid tie, using the same grid for a pair of different pictures.
   The detailed comparison must recover both identities and reject duplicates. */
static void detail_tests(int width, int height)
{
    CARD cards[3] = { 0 };
    BOOL mini = height == MINI_H;
    int n, phase, turn;
    g_cards = cards;
    g_card_count = 2;
    g_ready = 1;
    for (n = 0; n < 2; n++)
    {
        TEST_BITMAP b = make_bitmap(width, height, n + 7, 108, 13);
        BYTE* grid = mini ? cards[n].mini : cards[n].big;
        DETAIL* fine = mini ? &cards[n].mini_detail : &cards[n].big_detail;
        check(signature_from_bmp(b.bytes, b.size, mini ? MINI_W : BIG_W, height, grid, fine),
            "fine reference accepted");
        memset(grid, 128, SIGNATURE_BYTES);
        cards[n].has_mini = mini;
        cards[n].has_big = !mini;
        free(b.bytes);
    }
    for (n = 0; n < 2; n++)
    for (phase = -1; phase < (width % 2 ? 0 : 4); phase++)
    for (turn = 0; turn < 4; turn++)
    {
        int scale = phase < 0 ? 1 : 2;
        int w = width / scale, h = height / scale;
        int cols = turn % 2 ? h : w, rows = turn % 2 ? w : h;
        int stride = cols + 5;
        WORD* surface = (WORD*)calloc((size_t)stride * rows, sizeof(WORD));
        int x, y, found, orientation = -1;
        if (!surface) exit(2);
        for (y = 0; y < h; y++)
        for (x = 0; x < w; x++)
        {
            BYTE rgb[3];
            int col = turn == 0 ? x : turn == 1 ? h - 1 - y : turn == 2 ? w - 1 - x : y;
            int row = turn == 0 ? y : turn == 1 ? x : turn == 2 ? h - 1 - y : w - 1 - x;
            pixel(x * scale + (scale == 1 ? 0 : phase % 2), y * scale + (scale == 1 ? 0 : phase / 2), n + 7, rgb);
            surface[row * stride + col] = (WORD)(rgb[0] / 8 * 2048 + rgb[1] / 4 * 32 + rgb[2] / 8);
        }
        found = pochd_cards_identify(surface, stride * 2, cols, rows, &orientation);
        check(found == n && orientation == turn, "grid tie resolved by detail and rotation");
        cards[2] = cards[n];
        g_card_count = 3;
        orientation = -1;
        found = pochd_cards_identify(surface, stride * 2, cols, rows, &orientation);
        check(found == -1 && orientation == -1, "duplicate detail remains unresolved");
        g_card_count = 2;
        memset(surface, 0, (size_t)stride * rows * sizeof(WORD));
        check(pochd_cards_identify(surface, stride * 2, cols, rows, NULL) == -1, "unknown surface rejected");
        free(surface);
    }
    g_ready = 0;
    g_card_count = 0;
    g_cards = NULL;
}

int main(int argc, char** argv)
{
    int seed;
    BOOL standard_only = argc == 2 && strcmp(argv[1], "--standard-only") == 0;
    if (argc > 1 && !standard_only) { fprintf(stderr, "Usage: card_bitmap_test [--standard-only]\n"); return 2; }
    for (seed = 11; seed <= 113; seed += 51)
    {
        valid_bitmap(200, 290, seed, 40, 0, FALSE);
        valid_bitmap(50, 72, seed, 40, 0, FALSE);
        if (!standard_only)
        {
            valid_bitmap(199, 290, seed, 40, 0, FALSE);
            valid_bitmap(49, 72, seed, 40, 0, FALSE);
        }
    }
    valid_bitmap(50, 72, 37, 40, 0, FALSE);
    if (!standard_only)
    {
        valid_bitmap(199, 290, 29, 108, 13, TRUE);
        valid_bitmap(49, 72, 83, 108, 13, TRUE);
        valid_bitmap(200, 290, 29, 40, 13, TRUE);
        valid_bitmap(50, 72, 83, 40, 13, TRUE);
        malformed_bitmaps(200, 290); malformed_bitmaps(199, 290);
        malformed_bitmaps(50, 72); malformed_bitmaps(49, 72);
        detail_tests(200, 290); detail_tests(50, 72);
        detail_tests(199, 290); detail_tests(49, 72);
    }
    printf("%s: %d checks, %d failures%s\n", g_failures ? "FAIL" : "PASS", g_checks, g_failures,
        standard_only ? " (standard-width baseline only)" : "");
    return g_failures ? 1 : 0;
}
