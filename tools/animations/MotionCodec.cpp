// Developer tool: build with Build-MotionCodec.ps1. Never load compressed buffers from shared mods.
// Input is a bounded, little-endian stream of frame-major UE-local TRS samples in AnimSet order.
#include <acl/core/ansi_allocator.h>
#include <acl/compression/animation_clip.h>
#include <acl/compression/skeleton_error_metric.h>
#include <acl/algorithm/uniformly_sampled/encoder.h>
#include <acl/algorithm/uniformly_sampled/decoder.h>
#include <acl/decompression/default_output_writer.h>
#include <fstream>
#include <vector>
#include <string>
#include <cmath>
#include <iostream>

using namespace acl;
struct Header { uint32_t tracks, frames; float hz; };
struct Sample { float x, y, z, w, tx, ty, tz, sx, sy, sz; };
static_assert(sizeof(Header) == 12 && sizeof(Sample) == 40);
static void check(bool valid) { if (!valid) throw std::runtime_error("Invalid motion or stream"); }
static void validate(Header h) {
    check(h.tracks && h.tracks <= 1024 && h.frames >= 2 && uint64_t(h.tracks)*h.frames <= 4000000 &&
        h.hz > 0 && h.hz <= 240);
}
static void readback(const CompressedClip& data, const wchar_t* path) {
    check(data.is_valid(true).empty());
    const auto& c = get_clip_header(data);
    Header h{c.num_bones, c.num_samples, c.sample_rate};
    validate(h);
    std::ofstream output(path, std::ios::binary);
    output.write(reinterpret_cast<const char*>(&h), sizeof h);
    uniformly_sampled::DecompressionContext<uniformly_sampled::DebugDecompressionSettings> ctx;
    ctx.initialize(data);
    std::vector<Transform_32> pose(h.tracks);
    DefaultOutputWriter writer(pose.data(), c.num_bones);
    for (uint32_t frame=0; frame<h.frames; ++frame) {
        ctx.seek(float(frame)/h.hz, SampleRoundingPolicy::Nearest);
        ctx.decompress_pose(writer);
        for (const auto& t : pose) {
            auto q=t.rotation;
            auto p=t.translation;
            auto s=t.scale;
            Sample sample{quat_get_x(q),quat_get_y(q),quat_get_z(q),quat_get_w(q),
                vector_get_x(p),vector_get_y(p),vector_get_z(p),vector_get_x(s),vector_get_y(s),vector_get_z(s)};
            output.write(reinterpret_cast<const char*>(&sample), sizeof sample);
        }
    }
    check(output.flush().good());
}

int wmain(int argc, wchar_t** argv) try {
    ANSIAllocator allocator;
    check(argc == 4);
    std::ifstream input(argv[1], std::ios::binary);
#ifdef ARKIVE_REFERENCE_CHECK
    // Test-only: decode the known, locally installed fixture. Not an import format.
    if (std::wstring(argv[3]) == L"reference") {
        input.seekg(0, std::ios::end);
        auto size = input.tellg();
        check(size >= 64 && size <= 1024*1024);
        input.seekg(0);
        void* bytes = allocator.allocate(size_t(size), 16);
        input.read(reinterpret_cast<char*>(bytes),size);
        auto& clip = *static_cast<CompressedClip*>(bytes);
        check(input.good() && clip.get_size()==size);
        readback(clip,argv[2]);
        allocator.deallocate(bytes,size_t(size));
        return 0;
    }
#endif
    Header h{};
    input.read(reinterpret_cast<char*>(&h), sizeof h);
    validate(h);
    std::vector<RigidBone> bones(h.tracks);
    for (uint32_t i=0; i<h.tracks; ++i) {
        auto& b=bones[i];
        input.read(reinterpret_cast<char*>(&b.parent_index), sizeof b.parent_index);
        check(i ? b.parent_index<i : b.parent_index==k_invalid_bone_index);
        b.name = String(allocator, std::to_string(i).c_str());
        b.vertex_distance=10.0F;
        b.bind_transform=transform_identity_64();
    }
    RigidSkeleton skeleton(allocator, bones.data(), uint16_t(h.tracks));
    AnimationClip clip(allocator,skeleton,h.frames,h.hz,String(allocator,"Arkive"));
    for (uint32_t frame=0; frame<h.frames; ++frame)
        for (uint32_t i=0; i<h.tracks; ++i) {
            Sample s{};
            input.read(reinterpret_cast<char*>(&s),sizeof s);
            check(input.good() && std::abs(s.x*s.x+s.y*s.y+s.z*s.z+s.w*s.w-1.0F)<0.001F &&
                std::abs(s.tx)+std::abs(s.ty)+std::abs(s.tz)<100000 && s.sx==1 && s.sy==1 && s.sz==1);
            auto& b=clip.get_bones()[i];
            b.output_index=uint16_t(i);
            b.rotation_track.set_sample(frame, quat_normalize(quat_set(double(s.x),double(s.y),double(s.z),double(s.w))));
            b.translation_track.set_sample(frame, vector_set(double(s.tx),double(s.ty),double(s.tz)));
            b.scale_track.set_sample(frame,vector_set(1.0));
        }
    check(input.peek()==EOF);
    auto settings=get_default_compression_settings();
    TransformErrorMetric metric;
    settings.error_metric=&metric;
    OutputStats stats;
    CompressedClip* data=nullptr;
    auto error=uniformly_sampled::compress_clip(allocator,clip,settings,data,stats);
    if (!error.empty()) throw std::runtime_error(error.c_str());
    readback(*data,argv[3]);
    std::ofstream out(argv[2],std::ios::binary);
    out.write(reinterpret_cast<const char*>(data),data->get_size());
    check(out.flush().good());
    allocator.deallocate(data,data->get_size());
    return 0;
} catch(const std::exception& e) {
    std::cerr<<e.what()<<std::endl;
    return 1;
}
