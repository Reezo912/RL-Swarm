// Standalone C++17 ONNX Runtime edge inference runner for RL-Swarm Counter-UAS policies.
// Demonstrates Unity-independent onboard deployment (e.g., companion computer -> PX4 offboard)
// with zero per-tick heap allocations, persistent LSTM recurrent state propagation,
// and optional clearance-gated Hybrid MA-POCA+LSTM -> 3D True Proportional Navigation handoff.

#define ORT_API_MANUAL_INIT
#include "onnxruntime_c_api.h"

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <iomanip>
#include <iostream>
#include <numeric>
#include <stdexcept>
#include <string>
#include <vector>

namespace {

// Request C API v17 (forward-compatible across ONNX Runtime 1.17 .. 1.23+)
constexpr uint32_t kRequestedOrtApiVersion = 17;
constexpr float kPi = 3.14159265358979323846f;

struct Vec3 {
    float x, y, z;
};

inline Vec3 operator+(Vec3 a, Vec3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
inline Vec3 operator-(Vec3 a, Vec3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
inline Vec3 operator*(Vec3 a, float s) { return {a.x * s, a.y * s, a.z * s}; }
inline float Dot(Vec3 a, Vec3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
inline Vec3 Cross(Vec3 a, Vec3 b) {
    return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
}
inline float Norm(Vec3 a) { return std::sqrt(Dot(a, a)); }
inline float Clampf(float v, float lo, float hi) { return std::max(lo, std::min(v, hi)); }

struct LidarTable {
    std::array<Vec3, 37> dirs{};
    std::array<float, 37> max_ranges{};
    std::array<float, 37> scales{};

    LidarTable() {
        constexpr std::array<float, 17> kHorizAz = {
            0.f, 15.f, -15.f, 30.f, -30.f, 45.f, -45.f, 60.f, -60.f,
            75.f, -75.f, 95.f, -95.f, 125.f, -125.f, 155.f, -155.f};
        constexpr std::array<float, 10> kVertAz = {
            0.f, 22.f, -22.f, 45.f, -45.f, 75.f, -75.f, 115.f, -115.f, 180.f};

        size_t idx = 0;
        for (float deg : kHorizAz) {
            const float rad = deg * (kPi / 180.0f);
            dirs[idx] = {std::sin(rad), 0.0f, std::cos(rad)};
            max_ranges[idx] = 45.0f;
            scales[idx] = (45.0f + 8.0f) / 45.0f;
            ++idx;
        }
        const float elev = 22.0f * (kPi / 180.0f);
        const float ce = std::cos(elev);
        const float se = std::sin(elev);
        for (float sign : {1.0f, -1.0f}) {
            for (float deg : kVertAz) {
                const float rad = deg * (kPi / 180.0f);
                Vec3 d{std::sin(rad) * ce, sign * se, std::cos(rad) * ce};
                const float inv = 1.0f / std::max(Norm(d), 1e-6f);
                dirs[idx] = d * inv;
                max_ranges[idx] = 40.0f;
                scales[idx] = (40.0f + 8.0f) / 40.0f;
                ++idx;
            }
        }
    }
};

Vec3 InvertSoftRel(const float* u, float half_scale) {
    const Vec3 v{u[0], u[1], u[2]};
    const float mag = Norm(v);
    if (mag < 1e-5f) return {0.0f, 0.0f, 0.0f};
    const float dist = half_scale * mag / std::max(0.02f, 1.0f - std::min(mag, 0.98f));
    return v * (dist / mag);
}

// Zero-allocation clearance-gated Hybrid MA-POCA+LSTM -> 3D True Proportional Navigation blend.
// Mirrors ml/scripts/evaluate.py::HybridRLPNInterceptorPolicy identically.
float ApplyHybridGuidanceSingle(
    const LidarTable& lidar,
    const float* obs_lidar,  // [111]
    const float* obs_buf,    // [16 x 10]
    const float* obs_vec,    // [34]
    float* action_inout) {   // [4]: right, up, forward, yaw
    const bool track_valid = obs_vec[17] > 0.5f;
    const bool has_los = obs_vec[15] > 0.5f;
    const float staleness = obs_vec[16];
    const float jamming = obs_vec[21];
    if (!(track_valid && has_los && staleness < 0.25f && jamming < 0.20f)) {
        return 0.0f;
    }

    const Vec3 r_tgt = InvertSoftRel(&obs_vec[9], 25.0f);
    const float dist_tgt = Norm(r_tgt);
    const float agl_norm = Clampf(obs_vec[3], 0.0f, 0.98f);
    const float agl_m = 20.0f * agl_norm / std::max(0.02f, 1.0f - agl_norm);

    std::array<float, 37> dists{};
    std::array<bool, 37> hit_static{};
    float min_d = 45.0f;
    float fwd_d = 45.0f;
    for (size_t k = 0; k < 37; ++k) {
        const float comp = Clampf(obs_lidar[3 * k], 0.0f, 0.9999f);
        const bool is_hit = obs_lidar[3 * k + 1] > 0.5f;
        const float d = std::min(lidar.max_ranges[k], (8.0f * comp) / std::max(1e-3f, lidar.scales[k] - comp));
        dists[k] = d;
        hit_static[k] = is_hit;
        if (is_hit) {
            min_d = std::min(min_d, d);
            if (k < 5) fwd_d = std::min(fwd_d, d);
        }
    }

    const float c_all = Clampf((min_d - 8.0f) / 6.0f, 0.0f, 1.0f);
    const float c_fwd = Clampf((fwd_d - 10.0f) / 6.0f, 0.0f, 1.0f);
    const float c_agl = (dist_tgt < 12.0f) ? 1.0f : Clampf((agl_m - 6.0f) / 4.0f, 0.0f, 1.0f);
    const float alpha = c_all * c_fwd * c_agl;
    if (alpha <= 1e-3f) return 0.0f;

    constexpr float kRefSpeed = 23.0f;
    constexpr float kNavGain = 3.5f;
    const Vec3 v_rel{obs_vec[12] * kRefSpeed, obs_vec[13] * kRefSpeed, obs_vec[14] * kRefSpeed};
    const bool is_closest = obs_vec[29] > 0.5f;

    Vec3 v_des{0.0f, 0.0f, 0.0f};
    if (is_closest || dist_tgt < 26.0f) {
        const Vec3 r_hat = r_tgt * (1.0f / std::max(dist_tgt, 0.5f));
        const float v_c = std::max(6.0f, -Dot(v_rel, r_hat));
        const Vec3 omega = Cross(r_tgt, v_rel) * (1.0f / std::max(dist_tgt * dist_tgt, 4.0f));
        const Vec3 a_pn = Cross(omega, r_hat) * (kNavGain * v_c);
        const float t_look = std::min(0.85f, dist_tgt / kRefSpeed);
        v_des = r_hat * kRefSpeed + a_pn * t_look;
    } else {
        const Vec3 r_aim = InvertSoftRel(&obs_vec[26], 25.0f);
        const float aim_d = Norm(r_aim);
        v_des = r_aim * (kRefSpeed / std::max(aim_d, 0.5f)) + v_rel * 0.35f;
    }

    Vec3 repulse{0.0f, 0.0f, 0.0f};
    constexpr float kApfRange = 14.0f;
    bool fwd_blocked = false;
    for (size_t k = 0; k < 37; ++k) {
        if (!hit_static[k]) continue;
        if (k < 5 && dists[k] < 11.0f) fwd_blocked = true;
        if (dists[k] < kApfRange) {
            const float strength = std::min(((1.0f / std::max(dists[k], 0.8f)) - (1.0f / kApfRange)) * 18.0f, 22.0f);
            repulse = repulse - lidar.dirs[k] * strength;
        }
    }
    if (fwd_blocked && obs_vec[5] > 0.25f) repulse.y += 8.5f;

    for (size_t row = 0; row < 16; ++row) {
        const float* e = &obs_buf[row * 10];
        if (e[7] > 0.5f && e[6] > 0.5f) {
            const Vec3 rm = InvertSoftRel(e, 30.0f);
            const float dm = Norm(rm);
            if (dm > 0.2f && dm < 9.0f) repulse = repulse - rm * ((9.0f - dm) * 1.4f / dm);
        } else if (e[9] > 0.5f) {
            const Vec3 rh = InvertSoftRel(e, 30.0f);
            const float dh = Norm(rh);
            if (dh > 0.2f && dh < 24.0f) repulse = repulse - rh * ((24.0f - dh) * 1.2f / dh);
        }
    }
    if (dist_tgt >= 12.0f && agl_m < 7.0f) repulse.y += (7.0f - agl_m) * 1.8f;

    Vec3 v_tot = v_des + repulse;
    const float horiz = std::hypot(v_tot.x, v_tot.z);
    if (horiz > kRefSpeed) {
        const float s = kRefSpeed / horiz;
        v_tot.x *= s;
        v_tot.z *= s;
    }

    const std::array<float, 4> u_pn = {
        Clampf(v_tot.x / kRefSpeed, -1.0f, 1.0f),
        Clampf(v_tot.y / 11.0f, -1.0f, 1.0f),
        Clampf(v_tot.z / kRefSpeed, -1.0f, 1.0f),
        Clampf(std::atan2(r_tgt.x, r_tgt.z) / 0.85f, -1.0f, 1.0f),
    };
    for (size_t j = 0; j < 4; ++j) {
        action_inout[j] = Clampf((1.0f - alpha) * action_inout[j] + alpha * u_pn[j], -1.0f, 1.0f);
    }
    return alpha;
}

class OrtPolicyRunner {
public:
    OrtPolicyRunner(const std::string& model_path, int64_t batch_size, int intra_threads, bool hybrid_mode)
        : batch_size_(batch_size), hybrid_mode_(hybrid_mode) {
        api_ = OrtGetApiBase()->GetApi(kRequestedOrtApiVersion);
        if (!api_) {
            throw std::runtime_error("Failed to acquire ONNX Runtime C API v17.");
        }

        Check(api_->CreateEnv(ORT_LOGGING_LEVEL_WARNING, "cuas_edge_runner", &env_));
        Check(api_->CreateSessionOptions(&session_opts_));
        Check(api_->SetIntraOpNumThreads(session_opts_, intra_threads));
        Check(api_->SetInterOpNumThreads(session_opts_, 1));
        Check(api_->SetSessionGraphOptimizationLevel(session_opts_, ORT_ENABLE_ALL));
        Check(api_->CreateSession(env_, model_path.c_str(), session_opts_, &session_));
        Check(api_->CreateCpuMemoryInfo(OrtArenaAllocator, OrtMemTypeDefault, &mem_info_));
        Check(api_->GetAllocatorWithDefaultOptions(&allocator_));

        InspectModelAndPreallocate();
    }

    ~OrtPolicyRunner() {
        for (OrtValue* v : input_tensors_) {
            if (v) api_->ReleaseValue(v);
        }
        for (OrtValue* v : output_tensors_) {
            if (v) api_->ReleaseValue(v);
        }
        if (mem_info_) api_->ReleaseMemoryInfo(mem_info_);
        if (session_) api_->ReleaseSession(session_);
        if (session_opts_) api_->ReleaseSessionOptions(session_opts_);
        if (env_) api_->ReleaseEnv(env_);
    }

    OrtPolicyRunner(const OrtPolicyRunner&) = delete;
    OrtPolicyRunner& operator=(const OrtPolicyRunner&) = delete;

    // Runs one zero-allocation flight-control inference tick, propagates LSTM state,
    // and optionally applies clearance-gated Hybrid RL -> 3D True PN guidance handoff.
    void Step() {
        Check(api_->Run(
            session_,
            nullptr,
            input_name_ptrs_.data(),
            input_tensors_.data(),
            input_tensors_.size(),
            output_name_ptrs_.data(),
            output_name_ptrs_.size(),
            output_tensors_.data()));

        if (has_recurrent_) {
            std::memcpy(
                input_buffers_[recurrent_in_idx_].data(),
                output_buffers_[recurrent_out_idx_].data(),
                output_buffers_[recurrent_out_idx_].size() * sizeof(float));
        }

        if (hybrid_mode_ && can_run_hybrid_) {
            const float* lidar_buf = input_buffers_[obs0_idx_].data();
            const float* ent_buf = input_buffers_[obs1_idx_].data();
            const float* vec_buf = input_buffers_[obs2_idx_].data();
            float* acts = output_buffers_[action_out_idx_].data();
            float alpha_sum = 0.0f;
            for (int64_t b = 0; b < batch_size_; ++b) {
                alpha_sum += ApplyHybridGuidanceSingle(
                    lidar_table_,
                    lidar_buf + b * 111,
                    ent_buf + b * 160,
                    vec_buf + b * 34,
                    acts + b * 4);
            }
            last_hybrid_alpha_ = alpha_sum / static_cast<float>(batch_size_);
        }
    }

    const std::vector<float>& LastActions() const {
        return output_buffers_[action_out_idx_];
    }

    int64_t ActionDim() const { return action_dim_; }
    int64_t MemorySize() const { return mem_size_; }
    float LastHybridAlpha() const { return last_hybrid_alpha_; }

private:
    void Check(OrtStatus* status) const {
        if (status != nullptr) {
            std::string msg = api_->GetErrorMessage(status);
            api_->ReleaseStatus(status);
            throw std::runtime_error("ONNX Runtime error: " + msg);
        }
    }

    void InspectModelAndPreallocate() {
        size_t num_inputs = 0;
        Check(api_->SessionGetInputCount(session_, &num_inputs));

        input_names_.reserve(num_inputs);
        input_buffers_.resize(num_inputs);
        input_tensors_.resize(num_inputs, nullptr);

        size_t obs2_dim = 0;
        for (size_t i = 0; i < num_inputs; ++i) {
            char* raw_name = nullptr;
            Check(api_->SessionGetInputName(session_, i, allocator_, &raw_name));
            std::string name(raw_name);
            Check(api_->AllocatorFree(allocator_, raw_name));
            input_names_.push_back(name);

            OrtTypeInfo* type_info = nullptr;
            Check(api_->SessionGetInputTypeInfo(session_, i, &type_info));
            const OrtTensorTypeAndShapeInfo* tensor_info = nullptr;
            Check(api_->CastTypeInfoToTensorInfo(type_info, &tensor_info));
            size_t num_dims = 0;
            Check(api_->GetDimensionsCount(tensor_info, &num_dims));
            std::vector<int64_t> dims(num_dims);
            Check(api_->GetDimensions(tensor_info, dims.data(), num_dims));
            api_->ReleaseTypeInfo(type_info);

            size_t total = 1;
            for (int64_t& d : dims) {
                if (d <= 0) d = batch_size_;
                total *= static_cast<size_t>(d);
            }

            if (name == "obs_0") obs0_idx_ = i;
            if (name == "obs_1") obs1_idx_ = i;
            if (name == "obs_2") {
                obs2_idx_ = i;
                obs2_dim = static_cast<size_t>(dims.back());
            }
            if (name == "recurrent_in") {
                has_recurrent_ = true;
                recurrent_in_idx_ = i;
                mem_size_ = dims.back();
            }

            input_buffers_[i].assign(total, 0.0f);
            // Populate realistic synthetic non-zero sensor input (clear LiDAR, active LOS track in hybrid benchmark)
            if (name == "obs_0") {
                for (size_t k = 0; k < total; k += 3) {
                    input_buffers_[i][k] = 0.92f;
                }
            } else if (name == "obs_2" && hybrid_mode_ && obs2_dim == 34) {
                for (int64_t b = 0; b < batch_size_; ++b) {
                    float* v = &input_buffers_[i][static_cast<size_t>(b) * 34];
                    v[3] = 20.0f / 40.0f;  // 20m AGL
                    v[5] = 0.9f;           // ceiling margin
                    v[9] = 0.12f;
                    v[10] = -0.04f;
                    v[11] = 0.55f;         // target ~30m ahead
                    v[14] = -0.35f;        // closing relative velocity
                    v[15] = 1.0f;          // hasLos
                    v[16] = 0.02f;         // fresh track
                    v[17] = 1.0f;          // trackValid
                    v[29] = 1.0f;          // isClosestRole
                }
            } else if (name != "recurrent_in") {
                for (size_t k = 0; k < total; ++k) {
                    input_buffers_[i][k] = 0.05f * std::sin(static_cast<float>(k + 1));
                }
            }

            Check(api_->CreateTensorWithDataAsOrtValue(
                mem_info_,
                input_buffers_[i].data(),
                input_buffers_[i].size() * sizeof(float),
                dims.data(),
                dims.size(),
                ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT,
                &input_tensors_[i]));
        }

        can_run_hybrid_ = (obs2_dim == 34);
        if (hybrid_mode_ && !can_run_hybrid_) {
            throw std::runtime_error("--hybrid mode requires an InterceptorDrone model (obs_2 dim=34).");
        }

        for (const std::string& n : input_names_) {
            input_name_ptrs_.push_back(n.c_str());
        }

        size_t num_outputs = 0;
        Check(api_->SessionGetOutputCount(session_, &num_outputs));
        std::vector<std::string> all_outputs;
        for (size_t i = 0; i < num_outputs; ++i) {
            char* raw_name = nullptr;
            Check(api_->SessionGetOutputName(session_, i, allocator_, &raw_name));
            all_outputs.emplace_back(raw_name);
            Check(api_->AllocatorFree(allocator_, raw_name));
        }

        std::string chosen_action = "continuous_actions";
        for (const auto& o : all_outputs) {
            if (o == "deterministic_continuous_actions") {
                chosen_action = o;
                break;
            }
        }

        output_names_.push_back(chosen_action);
        action_out_idx_ = 0;
        if (has_recurrent_) {
            output_names_.push_back("recurrent_out");
            recurrent_out_idx_ = 1;
        }

        output_buffers_.resize(output_names_.size());
        output_tensors_.resize(output_names_.size(), nullptr);

        std::vector<int64_t> act_dims = {batch_size_, action_dim_};
        output_buffers_[action_out_idx_].assign(static_cast<size_t>(batch_size_ * action_dim_), 0.0f);
        Check(api_->CreateTensorWithDataAsOrtValue(
            mem_info_,
            output_buffers_[action_out_idx_].data(),
            output_buffers_[action_out_idx_].size() * sizeof(float),
            act_dims.data(),
            act_dims.size(),
            ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT,
            &output_tensors_[action_out_idx_]));

        if (has_recurrent_) {
            std::vector<int64_t> rec_dims = {batch_size_, 1, mem_size_};
            output_buffers_[recurrent_out_idx_].assign(static_cast<size_t>(batch_size_ * mem_size_), 0.0f);
            Check(api_->CreateTensorWithDataAsOrtValue(
                mem_info_,
                output_buffers_[recurrent_out_idx_].data(),
                output_buffers_[recurrent_out_idx_].size() * sizeof(float),
                rec_dims.data(),
                rec_dims.size(),
                ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT,
                &output_tensors_[recurrent_out_idx_]));
        }

        for (const std::string& n : output_names_) {
            output_name_ptrs_.push_back(n.c_str());
        }
    }

    const OrtApi* api_ = nullptr;
    OrtEnv* env_ = nullptr;
    OrtSessionOptions* session_opts_ = nullptr;
    OrtSession* session_ = nullptr;
    OrtMemoryInfo* mem_info_ = nullptr;
    OrtAllocator* allocator_ = nullptr;

    int64_t batch_size_ = 1;
    int64_t action_dim_ = 4;
    int64_t mem_size_ = 0;
    bool has_recurrent_ = false;
    bool hybrid_mode_ = false;
    bool can_run_hybrid_ = false;
    float last_hybrid_alpha_ = 0.0f;
    size_t obs0_idx_ = 0;
    size_t obs1_idx_ = 1;
    size_t obs2_idx_ = 2;
    size_t recurrent_in_idx_ = 0;
    size_t action_out_idx_ = 0;
    size_t recurrent_out_idx_ = 0;

    LidarTable lidar_table_{};

    std::vector<std::string> input_names_;
    std::vector<const char*> input_name_ptrs_;
    std::vector<std::vector<float>> input_buffers_;
    std::vector<OrtValue*> input_tensors_;

    std::vector<std::string> output_names_;
    std::vector<const char*> output_name_ptrs_;
    std::vector<std::vector<float>> output_buffers_;
    std::vector<OrtValue*> output_tensors_;
};

double Percentile(std::vector<double>& sorted, double p) {
    if (sorted.empty()) return 0.0;
    const double idx = (p / 100.0) * static_cast<double>(sorted.size() - 1);
    const size_t lo = static_cast<size_t>(std::floor(idx));
    const size_t hi = std::min(sorted.size() - 1, lo + 1);
    const double frac = idx - static_cast<double>(lo);
    return sorted[lo] * (1.0 - frac) + sorted[hi] * frac;
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 2) {
        std::cerr << "Usage: cuas_onnx_runner <model.onnx> [batch_size=1] [iters=2000] [threads=1] [--hybrid]\n";
        return 1;
    }

    const std::string model_path = argv[1];
    int64_t batch_size = 1;
    int iters = 2000;
    int threads = 1;
    bool hybrid_mode = false;

    std::vector<std::string> positional;
    for (int i = 2; i < argc; ++i) {
        std::string arg = argv[i];
        if (arg == "--hybrid") {
            hybrid_mode = true;
        } else {
            positional.push_back(arg);
        }
    }
    try {
        if (positional.size() > 0) batch_size = std::stoll(positional[0]);
        if (positional.size() > 1) iters = std::stoi(positional[1]);
        if (positional.size() > 2) threads = std::stoi(positional[2]);
    } catch (const std::exception&) {
        std::cerr << "Invalid numeric argument.\n"
                  << "Usage: cuas_onnx_runner <model.onnx> [batch_size=1] [iters=2000] [threads=1] [--hybrid]\n";
        return 1;
    }

    try {
        OrtPolicyRunner runner(model_path, batch_size, threads, hybrid_mode);

        for (int i = 0; i < 100; ++i) {
            runner.Step();
        }

        std::vector<double> latencies_us;
        latencies_us.reserve(static_cast<size_t>(iters));
        for (int i = 0; i < iters; ++i) {
            const auto t0 = std::chrono::steady_clock::now();
            runner.Step();
            const auto t1 = std::chrono::steady_clock::now();
            const double us = std::chrono::duration<double, std::micro>(t1 - t0).count();
            latencies_us.push_back(us);

            for (float a : runner.LastActions()) {
                if (!std::isfinite(a)) {
                    throw std::runtime_error("Non-finite action output detected.");
                }
            }
        }

        const double mean_us = std::accumulate(latencies_us.begin(), latencies_us.end(), 0.0) /
                               static_cast<double>(latencies_us.size());
        std::sort(latencies_us.begin(), latencies_us.end());
        const double p50_us = Percentile(latencies_us, 50.0);
        const double p95_us = Percentile(latencies_us, 95.0);
        const double p99_us = Percentile(latencies_us, 99.0);
        const double max_us = latencies_us.back();
        const double rate_hz = 1e6 / std::max(mean_us, 1e-3);

        std::cout << std::fixed << std::setprecision(3);
        std::cout << "[C++17 ORT" << (hybrid_mode ? " + HYBRID 3D-PN" : "") << "] model=" << model_path
                  << " | batch=" << batch_size
                  << " | threads=" << threads
                  << " | lstm=" << runner.MemorySize()
                  << " | iters=" << iters;
        if (hybrid_mode) {
            std::cout << " | pn_alpha=" << std::setprecision(2) << runner.LastHybridAlpha() << std::setprecision(3);
        }
        std::cout << "\n";
        std::cout << "  mean=" << (mean_us / 1000.0) << " ms"
                  << " | p50=" << (p50_us / 1000.0) << " ms"
                  << " | p95=" << (p95_us / 1000.0) << " ms"
                  << " | p99=" << (p99_us / 1000.0) << " ms"
                  << " | max=" << (max_us / 1000.0) << " ms"
                  << " | rate=" << std::setprecision(0) << rate_hz << " Hz\n";
        const auto& acts = runner.LastActions();
        std::cout << std::setprecision(4) << "  sample_action[0]=["
                  << acts[0] << ", " << acts[1] << ", " << acts[2] << ", " << acts[3] << "]\n";
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << "Fatal: " << ex.what() << "\n";
        return 1;
    }
}
