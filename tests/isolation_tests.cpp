#include "mod_services.hpp"
#include <Windows.h>
#include <fstream>
#include <iostream>
using namespace zml;
void check(bool v){if(!v)throw std::runtime_error("Isolation assertion failed");}
int main(){try{
    auto root=std::filesystem::temp_directory_path()/(L"zml-isolation-"+std::to_wstring(GetCurrentProcessId()));
    std::filesystem::create_directories(root);
    struct Cleanup{std::filesystem::path p;~Cleanup(){std::error_code ec;std::filesystem::remove_all(p,ec);}}cleanup{root};
    ModServices services;
    for(auto id:{"keybinds","maaend","visual"}) {
        auto dir=root/id;std::filesystem::create_directories(dir);
        std::ofstream(dir/"mod.ini")<<"[mod]\nid="<<id<<"\nlibrary=Fixture.dll\napi=1\nenabled=true\nruntime_toggle=true\n"<<(std::string(id)=="maaend"?"depends=keybinds\n":"");
        auto record=prepare_record(read_manifest(dir/"mod.ini"),root/"state"/id);services.publish(std::move(record));
    }
    auto manifestBefore=std::filesystem::last_write_time(root/"visual/mod.ini");
    check(services.module("ZML/Isolation/Begin/absent").find("ok=false")!=std::string::npos);
    check(services.module("ZML/Isolation/Begin/maaend").find("token=\"1\"")!=std::string::npos);
    check(services.module("ZML/Isolation/Begin/maaend").find("ok=false")!=std::string::npos);
    check(services.module("ZML/Activation/Desired").find("mask=\"110\"")!=std::string::npos);
    check(services.module("ZML/Activation/Commit/110").find("ok=true")!=std::string::npos);
    check(!services.is_enabled("visual")&&services.is_enabled("keybinds"));
    check(services.module("ZML/Isolation/End/99").find("ok=false")!=std::string::npos);
    check(services.module("ZML/Isolation/Heartbeat/1").find("ok=true")!=std::string::npos);
    check(services.module("ZML/Isolation/End/1").find("ok=true")!=std::string::npos);
    check(services.module("ZML/Activation/Commit/111").find("ok=true")!=std::string::npos&&services.is_enabled("visual"));
    check(services.module("ZML/Isolation/Begin/maaend").find("token=\"2\"")!=std::string::npos);
    check(services.module("ZML/Activation/Commit/110").find("ok=true")!=std::string::npos);
    Sleep(10020);
    check(services.module("ZML/Activation/Desired").find("mask=\"111\"")!=std::string::npos);
    check(services.module("ZML/Activation/Commit/111").find("ok=true")!=std::string::npos);
    check(std::filesystem::last_write_time(root/"visual/mod.ini")==manifestBefore);
    ModServices pair;
    for(auto id:{"menu","keybinds","owner","autofight","unrelated"}) {
        auto dir=root/("pair-"+std::string(id));std::filesystem::create_directories(dir);
        std::ofstream(dir/"mod.ini")<<"[mod]\nid="<<id<<"\nlibrary=Fixture.dll\napi=1\nenabled=true\nruntime_toggle=true\n"
            <<(std::string(id)=="owner"?"depends=menu\n":std::string(id)=="autofight"?"depends=keybinds\n":"");
        pair.publish(prepare_record(read_manifest(dir/"mod.ini"),root/"state"/id));
    }
    for(auto invalid:{"owner/owner","owner/absent","absent/autofight","owner/autofight/unrelated","owner"})
        check(pair.module(std::string("ZML/Isolation/BeginWith/")+invalid).find("ok=false")!=std::string::npos);
    check(pair.module("ZML/Isolation/BeginWith/owner/autofight").find("token=\"1\"")!=std::string::npos);
    check(pair.module("ZML/Activation/Desired").find("mask=\"11110\"")!=std::string::npos);
    check(pair.module("ZML/Activation/Commit/11110").find("ok=true")!=std::string::npos);
    check(pair.is_enabled("autofight") && pair.is_enabled("keybinds") && !pair.is_enabled("unrelated"));
    check(pair.module("ZML/Isolation/Begin/owner").find("ok=false")!=std::string::npos);
    check(pair.module("ZML/Isolation/End/1").find("ok=true")!=std::string::npos);
    check(pair.module("ZML/Activation/Commit/11111").find("ok=true")!=std::string::npos);
    check(pair.module("ZML/Isolation/Begin/owner").find("token=\"2\"")!=std::string::npos);
    check(pair.module("ZML/Activation/Desired").find("mask=\"10100\"")!=std::string::npos);
    check(pair.module("ZML/Activation/Commit/10100").find("ok=true")!=std::string::npos);
    check(pair.module("ZML/Isolation/End/2").find("ok=true")!=std::string::npos);
    check(pair.module("ZML/Isolation/BeginWith/owner/autofight").find("ok=false")!=std::string::npos);
    check(pair.module("ZML/Activation/Commit/11111").find("ok=true")!=std::string::npos);
    std::cout<<"PASS single active companion, both dependency trees, reject inactive/missing/extra peers, restore unrelated mods\n";
    ModServices legacyServices;
    for(auto id:{"owner","legacy"}) {
        auto dir=root/id;std::filesystem::create_directories(dir);
        std::ofstream(dir/"mod.ini")<<"[mod]\nid="<<id<<"\nlibrary=Fixture.dll\napi=1\nenabled=true\nruntime_toggle="<<(std::string(id)=="owner"?"true":"false")<<"\n";
        legacyServices.publish(prepare_record(read_manifest(dir/"mod.ini"),root/"state"/id));
    }
    check(legacyServices.module("ZML/Isolation/Begin/owner").find("Cannot safely suspend legacy mod")!=std::string::npos);
    std::cout<<"PASS isolation dependency closure, atomic activation, expiry, restore and manifest preservation\n";return 0;
}catch(const std::exception& e){std::cerr<<e.what()<<'\n';return 1;}}
