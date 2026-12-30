#pragma once
#include "zml_automation.h"
#include <array>
#include <algorithm>
#include <cmath>
namespace zml::automation {
struct InputState {
    std::array<bool,512> held{},down{},up{};
    float x=0,y=0,dx=0,dy=0,sx=0,sy=0;
    uint16_t buttons=0;
    void frame(){down.fill(false);up.fill(false);dx=dy=sx=sy=0;}
    bool apply(const ZmlInputV1& e) {
        if(e.size!=sizeof(e))return false;
        if(e.kind==ZML_RESET_INPUT){held.fill(false);buttons=0;return true;}
        if(e.kind==ZML_KEY_DOWN || e.kind==ZML_KEY_UP) {
            if(e.key<0 || e.key>=512)return false;
            auto on=e.kind==ZML_KEY_DOWN;down[e.key]=on&&!held[e.key];up[e.key]=!on&&held[e.key];held[e.key]=on;return true;
        }
        if(e.kind==ZML_SCROLL){sx+=static_cast<float>(e.x);sy-=static_cast<float>(e.y);return true;}
        if(e.kind==ZML_POINTER_RELATIVE){
            if(e.x < -8192||e.x > 8192||e.y < -8192||e.y > 8192)return false;
            dx+=static_cast<float>(e.x);dy+=static_cast<float>(e.y);return true;
        }
        if(e.kind<ZML_POINTER_DOWN || e.kind>ZML_POINTER_UP || e.contact<0 || e.contact>4)return false;
        auto nx=static_cast<float>(e.x),ny=static_cast<float>(e.y);dx+=nx-x;dy+=ny-y;x=nx;y=ny;
        if(e.kind!=ZML_POINTER_MOVE) {
            auto key=323+e.contact;bool on=e.kind==ZML_POINTER_DOWN;
            down[key]=on&&!held[key];up[key]=!on&&held[key];held[key]=on;
            if(on)buttons|=uint16_t(1<<e.contact);else buttons&=uint16_t(~(1<<e.contact));
        }
        return true;
    }
};
}
