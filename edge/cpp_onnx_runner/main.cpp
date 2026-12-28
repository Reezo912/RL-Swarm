// Standalone C++17 ONNX Runtime edge inference runner for RL-Swarm Counter-UAS policies.
// Demonstrates Unity-independent onboard deployment (e.g., companion computer -> PX4 offboard)
// with zero per-tick heap allocations and persistent LSTM recurrent state propagation.

#define ORT_API_MANUAL_INIT
#include "onnxruntime_c_api.h"

#include <algorithm>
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

class OrtPolicyRunner {
public:
    OrtPolicyRunner(const std::string& model_path, int64_t batch_size, int intra_threads)
        : batch_size_(batch_size) {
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

    // Runs one zero-allocation flight-control inference tick and propagates LSTM hidden state.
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
    }

    const std::vector<float>& LastActions() const {
        return output_buffers_[action_out_idx_];
    }

    int64_t ActionDim() const { return action_dim_; }
    int64_t MemorySize() const { return mem_size_; }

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

            if (name == "recurrent_in") {
                has_recurrent_ = true;
                recurrent_in_idx_ = i;
                mem_size_ = dims.back();
            }

            input_buffers_[i].assign(total, 0.0f);
            // Populate realistic synthetic non-zero sensor input (clear LiDAR = 1.0, zero LSTM init)
            if (name == "obs_0") {
                for (size_t k = 0; k < total; k += 3) {
                    input_buffers_[i][k] = 0.85f;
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

        // Pre-allocate action output tensor [batch_size, 4]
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

        // Pre-allocate LSTM recurrent output tensor [batch_size, 1, mem_size]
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
    size_t recurrent_in_idx_ = 0;
    size_t action_out_idx_ = 0;
    size_t recurrent_out_idx_ = 0;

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
        std::cerr << "Usage: cuas_onnx_runner <model.onnx> [batch_size=1] [iters=2000] [threads=1]\n";
        return 1;
    }

    const std::string model_path = argv[1];
    const int64_t batch_size = argc > 2 ? std::stoll(argv[2]) : 1;
    const int iters = argc > 3 ? std::stoi(argv[3]) : 2000;
    const int threads = argc > 4 ? std::stoi(argv[4]) : 1;

    try {
        OrtPolicyRunner runner(model_path, batch_size, threads);

        // Warmup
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
        std::cout << "[C++17 ORT] model=" << model_path
                  << " | batch=" << batch_size
                  << " | threads=" << threads
                  << " | lstm=" << runner.MemorySize()
                  << " | iters=" << iters << "\n";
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
