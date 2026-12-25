// Small out-of-process sampler. No scene files, plug-ins, scripts or external resources are loaded.
#include "ufbx.h"
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <vector>
#include <cstdint>

static int fail(const char *why) { fprintf(stderr, "%s\n", why); return 1; }
template <typename T> static void put(T value) { fwrite(&value, sizeof(T), 1, stdout); }

static void pose(const ufbx_matrix &m) {
    auto t = ufbx_matrix_to_transform(&m);
    for (double x : { t.translation.x, t.translation.y, t.translation.z,
                      t.rotation.x, t.rotation.y, t.rotation.z, t.rotation.w })
        put(float(x));
}

int main(int argc, char **argv) {
    if (argc != 3) return fail("Expected the target frame count and number of passes.");
    const int frames = atoi(argv[1]), repeats = atoi(argv[2]);
    if (frames < 2 || frames > 3600 || repeats < 1 || repeats > 16) return fail("Invalid timing.");
    FILE *f = fopen("source.fbx", "rb");
    if (!f) return fail("Cannot read the FBX.");
    fseek(f, 0, SEEK_END);
    long size = ftell(f);
    if (size <= 0 || size > 128 * 1024 * 1024) return fail("FBX must be at most 128 MiB.");
    rewind(f);
    std::vector<char> bytes(size);
    if (fread(bytes.data(), 1, size, f) != size_t(size)) return fail("Incomplete FBX.");
    fclose(f);
    ufbx_load_opts opts{};
    opts.file_format = UFBX_FILE_FORMAT_FBX;
    opts.ignore_geometry = opts.ignore_embedded = true;
    opts.load_external_files = false;
    opts.temp_allocator.memory_limit = opts.result_allocator.memory_limit = 256u << 20;
    opts.node_depth_limit = 128;
    opts.target_axes = ufbx_axes_right_handed_y_up;
    opts.target_unit_meters = 1.0;
    ufbx_error error{};
    auto scene = ufbx_load_memory(bytes.data(), bytes.size(), &opts, &error);
    if (!scene) return fail("Cannot decode FBX. Check the file format and size.");
    if (scene->anim_stacks.count != 1)
        return fail("Export exactly one animated take in the FBX.");
    auto take = scene->anim_stacks[0];
    double length = take->time_end - take->time_begin;
    if (!(length > 0 && length <= 600)) return fail("Invalid FBX duration. Export a take up to ten minutes long.");
    if (scene->nodes.count > 4096) return fail("Too many FBX nodes. Export just the rig and motion.");
    std::vector<ufbx_node*> bones;
    for (auto n : scene->nodes) if (n->bone) bones.push_back(n);
    if (bones.empty() || bones.size() > 1024 || bones.size() * frames > 1500000)
        return fail("Expected a single skeletal animation. Export the armature without extra objects.");
    if (!freopen("motion.bin", "wb", stdout)) return fail("Cannot write FBX samples.");
    put(uint32_t(bones.size())); put(frames); put(length);
    for (auto n : bones) {
        if (n->name.length > 512) return fail("FBX bone name too long.");
        put(uint32_t(n->name.length));
        fwrite(n->name.data, 1, n->name.length, stdout);
        auto p = n->parent;
        while (p && !p->bone) p = p->parent;
        put(n->typed_id); put(p ? p->typed_id : UINT32_MAX);
        auto bind = n->bind_pose ? ufbx_get_bone_pose(n->bind_pose, n) : nullptr;
        pose(bind ? bind->bone_to_world : n->node_to_world);
    }
    ufbx_evaluate_opts eval{};
    eval.temp_allocator.memory_limit = eval.result_allocator.memory_limit = 128u << 20;
    for (int i = 0; i < frames; ++i) {
        // Keep the final key for a single take. For repeated loops return to the first
        // pose at the seam, including the final frame of the action.
        double u = repeats == 1 ? double(i) / (frames - 1) : double(i * repeats % (frames - 1)) / (frames - 1);
        auto frame = ufbx_evaluate_scene(scene, take->anim, take->time_begin + length * u, &eval, &error);
        if (!frame) return fail("Cannot evaluate the FBX animation.");
        for (auto n : bones) pose(frame->nodes[n->typed_id]->node_to_world);
        ufbx_free_scene(frame);
    }
    ufbx_free_scene(scene);
    return fclose(stdout) != 0;
}
