import { TestBed } from '@angular/core/testing';
import { LANDING_STORIES, LandingScene, LandingSignState, LandingStoryId, TellableStory } from '../landing-stories';
import { LandingSceneComponent } from './landing-scene.component';

describe('LandingSceneComponent', () => {
  function render(scene: LandingScene, sign: LandingSignState, story: TellableStory = LandingStoryId.Maker) {
    const fixture = TestBed.createComponent(LandingSceneComponent);
    const set = (nextScene: LandingScene, nextSign: LandingSignState) => {
      fixture.componentRef.setInput('scene', nextScene);
      fixture.componentRef.setInput('sign', nextSign);
      fixture.detectChanges();
    };
    fixture.componentRef.setInput('story', LANDING_STORIES[story]);
    set(scene, sign);
    return { fixture, root: fixture.nativeElement as HTMLElement, set };
  }

  it('acts out every scene, hidden from screen readers', () => {
    for (const scene of Object.values(LandingScene)) {
      const { root } = render(scene, LandingSignState.Closed);

      expect(root.querySelector(`[data-scene="${scene}"]`)!.childElementCount).withContext(scene).toBeGreaterThan(0);
      expect(root.querySelector('svg')!.getAttribute('aria-hidden')).toBe('true');
    }
  });

  it('gives each step of a story its own scene, so none is skipped for being the same as the last', () => {
    for (const story of Object.values(LANDING_STORIES)) {
      const scenes = story.demo.stages.map(stage => stage.scene);

      expect(new Set(scenes).size).withContext(story.id).toBe(scenes.length);
    }
  });

  it('keeps the same shop from step to step, so its shutter can roll up when the app opens', () => {
    const { root, set } = render(LandingScene.Approve, LandingSignState.Ready);
    const shutter = root.querySelector('.s-shutter');
    expect(root.querySelector('.s-walker')).toBeNull();

    set(LandingScene.Open, LandingSignState.Open);

    expect(root.querySelector('.s-shutter')).toBe(shutter);
    expect(root.querySelector('svg')!.classList).toContain('is-open');
    expect(root.querySelector('.s-doorsign')!.textContent?.trim()).toBe('OPEN');
    expect(root.querySelectorAll('.s-walker').length).toBe(3);
  });

  it('keeps the shop open when an update fails', () => {
    const recover = LANDING_STORIES[LandingStoryId.Maker].demo.stages.find(s => s.scene === LandingScene.Recover)!;
    const { root } = render(recover.scene, recover.sign);

    expect(root.querySelector('svg')!.classList).toContain('is-open');
    expect(root.querySelectorAll('.s-walker').length).toBe(3);
  });

  it('has a working door only while the shop is open', () => {
    const { fixture, root, set } = render(LandingScene.Approve, LandingSignState.Ready);
    const steppedIn = jasmine.createSpy('stepIn');
    fixture.componentInstance.stepIn.subscribe(steppedIn);
    const door = () => root.querySelector<HTMLButtonElement>('button.door');
    expect(door()).toBeNull();
    expect(root.querySelector('.s-tag')).toBeNull();

    set(LandingScene.Open, LandingSignState.Open);
    expect(door()!.getAttribute('aria-label')).toBe('Step inside Anna’s Flowers');
    expect(root.querySelector('.s-tag')).not.toBeNull();
    door()!.click();

    expect(steppedIn).toHaveBeenCalledTimes(1);
  });

  it('swings the door open and clears the way as the visitor goes in', () => {
    const { fixture, root } = render(LandingScene.Open, LandingSignState.Open);
    fixture.componentRef.setInput('entering', true);
    fixture.detectChanges();

    expect(root.classList).toContain('is-entering');
    expect(root.querySelector('.a-ajar')).not.toBeNull();
    expect(root.querySelector('.s-doorsign')).toBeNull();
    expect(root.querySelector('.s-walker')).toBeNull();
  });

  it('freezes while paused', () => {
    const { fixture, root } = render(LandingScene.Watch, LandingSignState.Open);
    fixture.componentRef.setInput('paused', true);
    fixture.detectChanges();

    expect(root.classList).toContain('is-paused');
  });
});
