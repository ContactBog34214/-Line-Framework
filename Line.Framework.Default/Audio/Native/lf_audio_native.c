// Line.Framework.Default 的 miniaudio 薄封装：
// 对托管侧只暴露扁平的指针/标量接口，避免跨 P/Invoke 传 miniaudio 的大型结构体。
// miniaudio.h 为 MIT-0 / public domain，见文件尾部许可声明。

#define MA_NO_ENCODING
#define MA_NO_GENERATION
#define MA_NO_RESOURCE_MANAGER
#define MA_NO_NODE_GRAPH
#define MA_NO_ENGINE
#define MINIAUDIO_IMPLEMENTATION
#include "miniaudio.h"

#include <stdlib.h>
#include <string.h>

typedef void (*lf_data_callback)(void* userdata, float* output, int frame_count);
typedef void (*lf_notify_callback)(void* userdata, int type);

typedef struct lf_device {
    ma_device device;
    lf_data_callback callback;
    lf_notify_callback notify;
    void* userdata;
    ma_uint32 channels;
    int is_capture;
} lf_device;

typedef struct lf_context {
    ma_context context;
} lf_context;

static void lf_data_proc(ma_device* pDevice, void* pOutput, const void* pInput, ma_uint32 frameCount) {
    lf_device* d = (lf_device*)pDevice->pUserData;
    if (!d || !d->callback) return;
    if (d->is_capture) {
        d->callback(d->userdata, (float*)pInput, (int)frameCount);
    } else {
        d->callback(d->userdata, (float*)pOutput, (int)frameCount);
    }
}

static void lf_notify_proc(const ma_device_notification* pNotification) {
    lf_device* d = (lf_device*)pNotification->pDevice->pUserData;
    if (d && d->notify) {
        d->notify(d->userdata, (int)pNotification->type);
    }
}

// 只初始化指定后端（ma_backend 枚举值）；失败返回 NULL。
void* lf_ma_context_create_backend(int backend) {
    lf_context* c = (lf_context*)calloc(1, sizeof(lf_context));
    if (!c) return NULL;
    ma_backend b = (ma_backend)backend;
    ma_context_config cfg = ma_context_config_init();
    if (ma_context_init(&b, 1, &cfg, &c->context) != MA_SUCCESS) {
        free(c);
        return NULL;
    }
    return c;
}

const char* lf_ma_context_backend_name(void* handle) {
    if (!handle) return "none";
    lf_context* c = (lf_context*)handle;
    return ma_get_backend_name(c->context.backend);
}

void lf_ma_context_destroy(void* handle) {
    if (!handle) return;
    lf_context* c = (lf_context*)handle;
    ma_context_uninit(&c->context);
    free(c);
}

// 按方向取设备表：is_capture = 0 → 输出设备，1 → 输入设备。
static unsigned long lf_list_devices(lf_context* c, int is_capture, ma_device_info** out_infos) {
    ma_device_info* playback = NULL;
    ma_device_info* capture = NULL;
    ma_uint32 pcount = 0, ccount = 0;
    if (ma_context_get_devices(&c->context, &playback, &pcount, &capture, &ccount) != MA_SUCCESS) {
        *out_infos = NULL;
        return 0;
    }
    if (is_capture) {
        *out_infos = capture;
        return (unsigned long)ccount;
    }
    *out_infos = playback;
    return (unsigned long)pcount;
}

int lf_ma_device_count(void* handle, int is_capture) {
    if (!handle) return 0;
    lf_context* c = (lf_context*)handle;
    ma_device_info* infos = NULL;
    return (int)lf_list_devices(c, is_capture, &infos);
}

int lf_ma_device_info(void* handle, int is_capture, int index, char* name, int name_len, int* is_default) {
    if (!handle) return 0;
    lf_context* c = (lf_context*)handle;
    ma_device_info* infos = NULL;
    unsigned long count = lf_list_devices(c, is_capture, &infos);
    if (index < 0 || index >= (int)count) return 0;
    if (name && name_len > 0) {
        strncpy(name, infos[index].name, (size_t)name_len - 1);
        name[name_len - 1] = 0;
    }
    if (is_default) *is_default = infos[index].isDefault ? 1 : 0;
    return 1;
}

// device_index: -1 = 系统默认设备；channels/sample_rate <= 0 = 自动决定。
// is_capture = 0 输出设备（数据回调负责填 output），1 输入设备（数据回调从 input 取数据）。
// 返回的句柄同时是数据回调的 userdata（lf_device 里保存了托管传入的 callback/userdata）。
void* lf_ma_device_open(void* handle, int device_index, int is_capture, int channels, int sample_rate,
    lf_data_callback callback, lf_notify_callback notify, void* userdata,
    int* out_channels, int* out_sample_rate) {
    if (!handle) return NULL;
    lf_context* c = (lf_context*)handle;

    ma_device_info* infos = NULL;
    unsigned long count = lf_list_devices(c, is_capture, &infos);
    if (device_index >= (int)count) return NULL;

    lf_device* d = (lf_device*)calloc(1, sizeof(lf_device));
    if (!d) return NULL;

    ma_device_config cfg = ma_device_config_init(is_capture ? ma_device_type_capture : ma_device_type_playback);
    ma_format format = ma_format_f32;
    /* 输入：channels <= 0 表示「自动」，透传 0 让 miniaudio 使用设备原生声道数；
       输出：默认 2 声道（历史行为）。 */
    ma_uint32 ch = channels > 0 ? (ma_uint32)channels : (is_capture ? 0 : 2);
    if (is_capture) {
        cfg.capture.format = format;
        cfg.capture.channels = ch;
        cfg.sampleRate = sample_rate > 0 ? (ma_uint32)sample_rate : 0;
        if (device_index >= 0) cfg.capture.pDeviceID = &infos[device_index].id;
    } else {
        cfg.playback.format = format;
        cfg.playback.channels = ch;
        cfg.sampleRate = sample_rate > 0 ? (ma_uint32)sample_rate : 0;
        if (device_index >= 0) cfg.playback.pDeviceID = &infos[device_index].id;
    }
    cfg.dataCallback = lf_data_proc;
    cfg.notificationCallback = lf_notify_proc;
    cfg.pUserData = d;
    /* 低延迟：周期 10ms × 2 段（PulseAudio 默认 25ms × 3 段 = 75ms，回环延迟过高） */
    cfg.performanceProfile = ma_performance_profile_low_latency;
    cfg.periodSizeInMilliseconds = 10;
    cfg.periods = 2;

    d->callback = callback;
    d->notify = notify;
    d->userdata = userdata;
    d->is_capture = is_capture;
    if (ma_device_init(&c->context, &cfg, &d->device) != MA_SUCCESS) {
        free(d);
        return NULL;
    }

    d->channels = is_capture ? d->device.capture.channels : d->device.playback.channels;
    if (out_channels) *out_channels = (int)d->channels;
    if (out_sample_rate) *out_sample_rate = (int)d->device.sampleRate;
    return d;
}

/* 打开后再绑定数据回调的 userdata（打开时还不知道托管对象地址时用）。 */
void lf_ma_device_set_userdata(void* device_handle, void* userdata) {
    if (!device_handle) return;
    lf_device* d = (lf_device*)device_handle;
    d->userdata = userdata;
}

int lf_ma_device_start(void* device_handle) {
    if (!device_handle) return -1;
    lf_device* d = (lf_device*)device_handle;
    return ma_device_start(&d->device) == MA_SUCCESS ? 0 : -1;
}

void lf_ma_device_stop(void* device_handle) {
    if (!device_handle) return;
    lf_device* d = (lf_device*)device_handle;
    ma_device_stop(&d->device);
}

void lf_ma_device_close(void* device_handle) {
    if (!device_handle) return;
    lf_device* d = (lf_device*)device_handle;
    ma_device_uninit(&d->device);
    free(d);
}

typedef struct lf_decoder {
    ma_decoder dec;
    void* mem; /* 内存解码时保存一份拷贝，close 时释放 */
} lf_decoder;

static void* lf_decoder_wrap(lf_decoder* d, int* out_channels, int* out_sample_rate, long long* out_frames) {
    *out_channels = (int)d->dec.outputChannels;
    *out_sample_rate = (int)d->dec.outputSampleRate;
    ma_uint64 len = 0;
    if (ma_decoder_get_length_in_pcm_frames(&d->dec, &len) == MA_SUCCESS) {
        *out_frames = (long long)len;
    } else {
        *out_frames = -1;
    }
    return d;
}

void* lf_ma_decoder_open_file(const char* path, int format, int* out_channels, int* out_sample_rate, long long* out_frames) {
    lf_decoder* d = (lf_decoder*)calloc(1, sizeof(lf_decoder));
    if (!d) return NULL;
    ma_decoder_config cfg = ma_decoder_config_init((ma_format)format, 0, 0);
    if (ma_decoder_init_file(path, &cfg, &d->dec) != MA_SUCCESS) {
        free(d);
        return NULL;
    }
    return lf_decoder_wrap(d, out_channels, out_sample_rate, out_frames);
}

void* lf_ma_decoder_open_memory(const void* data, int len, int format, int* out_channels, int* out_sample_rate, long long* out_frames) {
    lf_decoder* d = (lf_decoder*)calloc(1, sizeof(lf_decoder));
    if (!d) return NULL;
    d->mem = malloc((size_t)len);
    if (!d->mem) {
        free(d);
        return NULL;
    }
    memcpy(d->mem, data, (size_t)len);
    ma_decoder_config cfg = ma_decoder_config_init((ma_format)format, 0, 0);
    if (ma_decoder_init_memory(d->mem, (size_t)len, &cfg, &d->dec) != MA_SUCCESS) {
        free(d->mem);
        free(d);
        return NULL;
    }
    return lf_decoder_wrap(d, out_channels, out_sample_rate, out_frames);
}

int lf_ma_decoder_read(void* handle, void* out, int frame_count, int* out_read) {
    lf_decoder* d = (lf_decoder*)handle;
    ma_uint64 read = 0;
    ma_result r = ma_decoder_read_pcm_frames(&d->dec, out, (ma_uint64)frame_count, &read);
    *out_read = (int)read;
    return (r == MA_SUCCESS || r == MA_AT_END) ? 0 : -1;
}

void lf_ma_decoder_close(void* handle) {
    if (!handle) return;
    lf_decoder* d = (lf_decoder*)handle;
    ma_decoder_uninit(&d->dec);
    free(d->mem);
    free(d);
}

void lf_ma_free(void* ptr) {
    free(ptr);
}
