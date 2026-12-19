// Text rewrites of translated MSL, and what they read in it (mslpatch.cpp): pure functions of the text, which the
// pipeline files and the driver's tests include. Each gives the text back unchanged where what it looks for isn't
// there.
#pragma once
#include <string>
#include <vector>

// Whether a fragment shader's every store is to the selection mask, so it gets a state without them
bool kmtlMslStoresOnlySelection(const std::string& msl);
// The fragment stage without its stores to the selection mask ("" without a fragment function or such a store, or
// with one it can't take out)
std::string kmtlMslWithoutSelectionStores(std::string msl);
// A shader override's MSL with the specialization values of the translation it replaces
std::string kmtlMslKeepSpecialization(std::string msl, const std::string& translated);
// A ray tracing kernel with its traces as intersector calls (KSA_MTL_IVA_RAY_SEARCH), or unchanged when a trace doesn't
// have the expected shape
std::string kmtlMslRtIntersectors(const std::string& msl);
// The field types and names of a struct in translated MSL (none when it has no such struct)
std::vector<std::string> kmtlMslStructFields(const std::string& msl, const std::string& name, std::vector<std::string>* names);
// The translation's own edits (translate.mm): multiview's layer as the view index; arrays of acceleration structures
// passed as device pointers
std::string kmtlMslViewLayer(std::string msl);
std::string kmtlMslAccelArrays(const std::string& msl);
// Writes to the named images (16-bit float formats) rounded to the nearest half first: Apple GPUs round a float written
// to a 16-bit float image toward zero
std::string kmtlMslRoundHalfWrites(std::string msl, const std::vector<std::string>& images);
