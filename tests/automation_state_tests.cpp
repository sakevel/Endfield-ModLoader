#include "automation_state.hpp"
#include <stdexcept>
static_assert(sizeof(ZmlInputV1) == 24 && sizeof(ZmlAutomationV1) == 48, "Automation V1 x64 ABI");
using namespace zml::automation;
void check(bool v){if(!v)throw std::runtime_error("Input assertion failed");}
int main(){InputState s;
    for(int i=0;i<100;++i){
        s.frame();check(s.apply({sizeof(ZmlInputV1),ZML_KEY_DOWN,119,0,0,0}));check(s.held[119]&&s.down[119]);
        s.frame();check(s.held[119]&&!s.down[119]);check(s.apply({sizeof(ZmlInputV1),ZML_KEY_UP,119,0,0,0}));check(!s.held[119]&&s.up[119]);
        s.frame();check(s.apply({sizeof(ZmlInputV1),ZML_POINTER_DOWN,0,200,300,0}));check(s.buttons==1&&s.held[323]);
        s.frame();check(s.apply({sizeof(ZmlInputV1),ZML_POINTER_MOVE,0,210,305,0}));check(s.dx==10&&s.dy==5&&s.buttons==1);
        s.frame();check(s.apply({sizeof(ZmlInputV1),ZML_POINTER_UP,0,210,305,0}));check(!s.buttons&&s.up[323]);
    }
    check(!s.apply({0,ZML_KEY_DOWN,1,0,0,0}));check(!s.apply({sizeof(ZmlInputV1),ZML_KEY_DOWN,512,0,0,0}));
    check(!s.apply({sizeof(ZmlInputV1),ZML_POINTER_DOWN,0,0,0,5}));
    s.frame();check(s.apply({sizeof(ZmlInputV1),ZML_POINTER_RELATIVE,0,600,-900,0}));
    check(s.x==210&&s.y==305&&s.dx==600&&s.dy==-900);
    check(!s.apply({sizeof(ZmlInputV1),ZML_POINTER_RELATIVE,0,8193,0,0}));
    s.apply({sizeof(ZmlInputV1),ZML_RESET_INPUT,0,0,0,0});check(!s.held[119]&&!s.buttons);return 0;
}
