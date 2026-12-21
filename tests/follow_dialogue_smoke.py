"""Browser regression checks for both automatic dialogue-follow modes."""

from __future__ import annotations

import os
from pathlib import Path

from playwright.sync_api import sync_playwright


ROOT = Path(__file__).resolve().parents[1]
os.environ.setdefault("PLAYWRIGHT_BROWSERS_PATH", str(ROOT / ".data" / "playwright-browsers"))


def main() -> None:
    errors: list[str] = []
    executable = next(Path(os.environ["PLAYWRIGHT_BROWSERS_PATH"]).glob("chromium-*/chrome-win64/chrome.exe"))
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(headless=True, executable_path=str(executable))
        page = browser.new_page(viewport={"width": 1920, "height": 1080})
        page.on("pageerror", lambda error: errors.append(str(error)))
        page.route("**/api/sessions", lambda route: route.fulfill(
            status=200, content_type="application/json", body='{"sessions":[]}'))
        page.route("**/api/events**", lambda route: route.fulfill(
            status=200, content_type="application/json", body='{"events":[]}'))
        response = page.goto("http://127.0.0.1:8766/projects/replaced/capture", wait_until="networkidle")
        assert response and response.status == 200
        page.evaluate("""() => {
          const session={session_id:'test-session',source_type:'file',source_start:0,requested_duration:30,
            state:'complete',language:'pt',config_json:{path:'test.avi',duration:30,video_duration:60,block_index:1}};
          currentSession=session;sessions=[session];activeSessionId=session.session_id;
          events=[{event_id:'event-a',session_id:'test-session',sequence:1,start_time:10,end_time:18,
            original_text:'Saia daqui.',processed_text:'Saia daqui.',corrected_text:null,confidence:.9,
            review_status:'pending',segment_id:'file',bbox_json:[0,0,20,20],assets_json:[],
            normalized_text:'saia daqui',frame_id:0,timing_quality:'exact_pts',timing_error_ms:0}];
          selectedEventId='';window.__seeks=[];window.seekVideoTo=(value)=>window.__seeks.push(value);
          window.api=async()=>({});
          renderRows();renderTimeline();

          const player=$('#videoPlayer');let mediaTime=9,frameCallback=null,pausedState=true;
          Object.defineProperties(player,{
            paused:{configurable:true,get:()=>pausedState},
            seeking:{configurable:true,get:()=>false},
            currentTime:{configurable:true,get:()=>mediaTime,set:value=>{mediaTime=value;}},
            duration:{configurable:true,get:()=>60}
          });
          player.requestVideoFrameCallback=callback=>{frameCallback=callback;return 1;};
          player.cancelVideoFrameCallback=()=>{frameCallback=null;};
          window.__advanceVideoFrame=time=>{
            mediaTime=time;const callback=frameCallback;frameCallback=null;
            if(callback)callback(0,{mediaTime:time});
          };
          window.__setPaused=value=>{pausedState=value;player.dispatchEvent(new Event(value?'pause':'play'));};
          window.__movePlayhead=time=>{mediaTime=time;player.dispatchEvent(new Event('seeked'));};
          lastTimelinePlaybackTime=mediaTime;
        }""")

        button = page.locator("#followDialogue")
        button.click()
        assert button.get_attribute("aria-pressed") == "true"
        assert button.inner_text() == "✓"
        assert "active" in (button.get_attribute("class") or "").split()
        assert button.get_attribute("aria-label") == "Desativar seleção automática ao cruzar o início"
        assert button.get_attribute("title") == "Ativo: seleciona cada diálogo ao cruzar o início e mantém a seleção. Clique para desativar."
        page.evaluate("window.__setPaused(false)")
        page.evaluate("window.__advanceVideoFrame(9.5)")
        assert page.evaluate("selectedEventId") == ""
        page.evaluate("window.__advanceVideoFrame(10.1)")
        assert page.evaluate("selectedEventId") == "event-a"
        assert page.evaluate("window.__seeks") == [], "Automatic selection must not move the video playhead."

        page.evaluate("window.__setPaused(true)")
        button.click()
        assert button.get_attribute("aria-pressed") == "false"
        assert button.inner_text() == "◎"
        assert "active" not in (button.get_attribute("class") or "").split()
        assert button.get_attribute("aria-label") == "Ativar seleção automática ao cruzar o início"
        assert page.evaluate("localStorage.getItem('dubsync.followDialogue')") == "false"

        active_button = page.locator("#followActiveDialogue")
        active_button.click()
        assert active_button.get_attribute("aria-pressed") == "true"
        assert active_button.inner_text() == "●"
        assert page.locator("#followDialogue").get_attribute("aria-pressed") == "false"
        assert page.evaluate("selectedEventId") == "event-a", "Activation should select the subtitle under a paused playhead."
        assert page.locator(".event-row.selected").get_attribute("data-id") == "event-a"
        page.evaluate("window.__movePlayhead(18.5)")
        assert page.evaluate("selectedEventId") == "", "Moving the paused playhead out of a subtitle should clear selection."
        assert page.locator(".event-row.selected").count() == 0
        assert page.locator("#selectedEventLabel").inner_text() == "Nenhum evento"

        page.evaluate("window.__movePlayhead(10.5)")
        assert page.evaluate("selectedEventId") == "event-a", "Seeking the paused playhead over a subtitle should select it."
        page.evaluate("window.__setPaused(false)")
        page.evaluate("window.__advanceVideoFrame(18.5)")
        assert page.evaluate("selectedEventId") == "", "Playback should clear selection after leaving the subtitle."
        page.evaluate("window.__setPaused(true)")
        active_button.click()
        assert active_button.get_attribute("aria-pressed") == "false"
        assert page.evaluate("localStorage.getItem('dubsync.followActiveDialogue')") == "false"
        assert not errors, errors
        browser.close()
    print("Automatic dialogue follow smoke passed")


if __name__ == "__main__":
    main()
