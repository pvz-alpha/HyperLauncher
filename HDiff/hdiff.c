#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <share.h>
#include <errno.h>

#include "upstream/patch.h"

#define _CompressPlugin_zlib
#define _CompressPlugin_bz2
#define _CompressPlugin_lzma
#define _CompressPlugin_lzma2
#define _CompressPlugin_lz4
#define _CompressPlugin_zstd
#define ZSTD_STATIC_LINKING_ONLY
#include "zstd-prefix.h"
#include "upstream/decompress_plugin_demo.h"

typedef int (*report_fn)(void* context, int64_t output_bytes);

typedef struct {
    report_fn report;
    void* context;
    size_t transferred;
    int64_t output_bytes;
} progress;

typedef struct {
    FILE* handle;
    hpatch_StreamPos_t position;
    progress* transfer;
} patch_file;

typedef struct {
    hpatch_TDecompress* decoder;
    unsigned char* memory;
    size_t capacity;
} window_patch;

#define MAX_PATCH_MEMORY (256 * 1024 * 1024)

enum hdiff_result {
    HDIFF_APPLIED = 0,
    HDIFF_UNSUPPORTED = 1,
    HDIFF_FAILED = 2
};

static hpatch_BOOL report_transfer(progress* transfer, size_t count, int writing)
{
    if (!transfer->report) return hpatch_TRUE;

    transfer->transferred += count;
    if (writing) transfer->output_bytes += count;

    // 合并原生 I/O 回调，每处理约 1 MiB 检查取消并报告新增产出。
    if (transfer->transferred < 1024 * 1024) return hpatch_TRUE;
    if (!transfer->report(transfer->context, transfer->output_bytes)) return hpatch_FALSE;

    transfer->transferred = 0;
    transfer->output_bytes = 0;
    return hpatch_TRUE;
}

static hpatch_BOOL read_input(const hpatch_TStreamInput* stream, hpatch_StreamPos_t offset,
                             unsigned char* start, unsigned char* end)
{
    patch_file* file = (patch_file*)stream->streamImport;
    const size_t count = end - start;
    if (offset > stream->streamSize || count > stream->streamSize - offset) return hpatch_FALSE;
    if (offset != file->position && _fseeki64(file->handle, (__int64)offset, SEEK_SET) != 0) return hpatch_FALSE;
    if (fread(start, 1, count, file->handle) != count) return hpatch_FALSE;

    file->position = offset + count;
    return report_transfer(file->transfer, count, 0);
}

static hpatch_BOOL write_output(const hpatch_TStreamOutput* stream, hpatch_StreamPos_t offset,
                               const unsigned char* start, const unsigned char* end)
{
    patch_file* file = (patch_file*)stream->streamImport;
    const size_t count = end - start;
    if (offset != file->position || offset > stream->streamSize ||
        count > stream->streamSize - offset) return hpatch_FALSE;
    if (fwrite(start, 1, count, file->handle) != count) return hpatch_FALSE;

    file->position += count;
    return report_transfer(file->transfer, count, 1);
}

static int match_input_size(FILE* file, int64_t expected)
{
    return _fseeki64(file, 0, SEEK_END) == 0 && _ftelli64(file) == expected &&
           _fseeki64(file, 0, SEEK_SET) == 0;
}

static int select_decoder(const char* type, hpatch_TDecompress* result)
{
    const hpatch_TDecompress* const decoders[] = {
        &zlibDecompressPlugin, &bz2DecompressPlugin, &lzmaDecompressPlugin,
        &lzma2DecompressPlugin, &zstdDecompressPlugin, &lz4DecompressPlugin
    };

    for (size_t i = 0; i < sizeof(decoders) / sizeof(decoders[0]); ++i) {
        if (decoders[i]->is_can_open(type)) {
            // 插件记录本次解压的错误状态，副本归单次调用所有。
            *result = *decoders[i];
            return 1;
        }
    }
    return 0;
}

static hpatch_BOOL prepare_window(winpatch_listener_t* listener, const hpatch_windowDiffInfo* info,
                                 hpatch_TDecompress** decoder, struct hpatch_TChecksum** checksum,
                                 hpatch_BOOL* check_new, hpatch_BOOL* check_old, hpatch_BOOL* check_diff,
                                 unsigned char** memory, unsigned char** memory_end)
{
    const window_patch* patch = (const window_patch*)listener->import;
    (void)info;
    *decoder = patch->decoder;
    *checksum = NULL;
    // 安装流程在复制后统一核对 verify_files 中的目标摘要。
    *check_new = *check_old = *check_diff = hpatch_FALSE;
    *memory = patch->memory;
    *memory_end = patch->memory + patch->capacity;
    return hpatch_TRUE;
}

int hdiff_apply(const wchar_t* old_path, const wchar_t* diff_path, const wchar_t* output_path,
                int64_t old_size, int64_t diff_size, int64_t output_size,
                report_fn report, void* context)
{
    enum hdiff_result result = HDIFF_FAILED;
    progress transfer = { report, context, 0, 0 };
    patch_file diff = { NULL, 0, &transfer };
    patch_file old = { NULL, 0, &transfer };
    patch_file output = { NULL, 0, &transfer };
    hpatch_singleCompressedDiffInfo single;
    hpatch_compressedDiffInfo multi;
    hpatch_windowDiffInfo window;
    hpatch_TDecompress plugin;
    hpatch_TDecompress* decoder = NULL;
    unsigned char* memory = NULL;
    size_t capacity = 8 * 1024 * 1024;

    if (old_size < 0 || diff_size < 0 || output_size < 0) return HDIFF_FAILED;

    diff.handle = _wfsopen(diff_path, L"rb", _SH_DENYWR);
    if (!diff.handle || !match_input_size(diff.handle, diff_size)) goto finish;
    hpatch_TStreamInput diff_stream = { 0 };
    diff_stream.streamImport = &diff;
    diff_stream.streamSize = (hpatch_StreamPos_t)diff_size;
    diff_stream.read = read_input;

    const int is_single = getSingleCompressedDiffInfo(&single, &diff_stream, 0);
    const int is_window = !is_single && getWindowDiffInfo(&window, &diff_stream, 0);
    const char* compress_type;
    int compressed;
    // 先约束归档声明的空间和输入尺寸，再打开输出文件。
    if (is_single) {
        if (single.oldDataSize != (hpatch_StreamPos_t)old_size ||
            single.newDataSize != (hpatch_StreamPos_t)output_size ||
            single.stepMemSize > MAX_PATCH_MEMORY || single.diffDataPos > diff_stream.streamSize ||
            (single.compressedSize ? single.compressedSize : single.uncompressedSize) !=
                diff_stream.streamSize - single.diffDataPos) goto finish;

        compress_type = single.compressType;
        compressed = single.compressedSize != 0;
        capacity += single.stepMemSize;
    } else if (is_window) {
        if (window.oldDataSize != (hpatch_StreamPos_t)old_size ||
            window.newDataSize != (hpatch_StreamPos_t)output_size ||
            window.maxStepMemSize > MAX_PATCH_MEMORY ||
            window.maxWindowOldSize > MAX_PATCH_MEMORY - window.maxStepMemSize) goto finish;

        compress_type = window.compressType;
        compressed = window.compressedSize != 0;
        capacity += (size_t)(window.maxWindowOldSize + window.maxStepMemSize);
    } else if (getCompressedDiffInfo(&multi, &diff_stream)) {
        if (multi.oldDataSize != (hpatch_StreamPos_t)old_size ||
            multi.newDataSize != (hpatch_StreamPos_t)output_size) goto finish;
        compress_type = multi.compressType;
        compressed = multi.compressedCount != 0;
    } else {
        result = HDIFF_UNSUPPORTED;
        goto finish;
    }

    if (compressed) {
        if (!select_decoder(compress_type, &plugin)) {
            result = HDIFF_UNSUPPORTED;
            goto finish;
        }
        decoder = &plugin;
    }

    old.handle = _wfsopen(old_path, L"rb", _SH_DENYWR);
    if (!old.handle || !match_input_size(old.handle, old_size)) goto finish;
    hpatch_TStreamInput old_stream = { 0 };
    old_stream.streamImport = &old;
    old_stream.streamSize = (hpatch_StreamPos_t)old_size;
    old_stream.read = read_input;

    memory = malloc(capacity);
    if (!memory) goto finish;

    output.handle = _wfsopen(output_path, L"wb", _SH_DENYRW);
    if (!output.handle) goto finish;
    hpatch_TStreamOutput output_stream = { 0 };
    output_stream.streamImport = &output;
    output_stream.streamSize = (hpatch_StreamPos_t)output_size;
    output_stream.write = write_output;

    hpatch_BOOL applied;
    if (is_single) {
        applied = patch_single_compressed_diff(&output_stream, &old_stream, &diff_stream, single.diffDataPos,
            single.uncompressedSize, single.compressedSize, decoder, single.coverCount, single.stepMemSize,
            memory, memory + capacity, NULL, 1);
    } else if (is_window) {
        window_patch patch = { decoder, memory, capacity };
        winpatch_listener_t listener = { &patch, prepare_window, NULL };
        applied = patch_window_diff(&listener, &output_stream, &old_stream, &diff_stream, 0, 1) == kWindowPatch_ok;
    } else {
        applied = patch_decompress_with_cache(&output_stream, &old_stream, &diff_stream, decoder, memory, memory + capacity);
    }
    if (applied &&
        output.position == output_stream.streamSize && (!report || report(context, transfer.output_bytes)))
        result = HDIFF_APPLIED;

finish:
    free(memory);
    if (output.handle) {
        if (fclose(output.handle) != 0) result = HDIFF_FAILED;
        if (result != HDIFF_APPLIED) _wremove(output_path);
    }
    if (old.handle) fclose(old.handle);
    if (diff.handle) fclose(diff.handle);
    return result;
}
